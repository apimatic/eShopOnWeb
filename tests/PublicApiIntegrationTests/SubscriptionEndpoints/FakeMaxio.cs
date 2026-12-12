using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

public enum WriteFault
{
    None,
    /// <summary>Maxio applies the write, then the connection drops before the response arrives.</summary>
    DropAfterCommit,
    /// <summary>The connection drops before Maxio applies the write.</summary>
    DropBeforeCommit,
    /// <summary>Maxio refuses the write with a 422 validation error.</summary>
    Reject422,
}

/// <summary>
/// An in-process stand-in for the Maxio API, plugged in as the SDK's primary HttpMessageHandler.
/// Stateful (customers, subscriptions), counts writes, and can inject faults. No network traffic.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    private readonly object _lock = new();
    private int _nextId = 1000;

    public string FamilyHandle { get; set; } = "test-family";
    public List<JsonObject> Products { get; } = new();
    public bool AlwaysFullProductPages { get; set; }

    /// <summary>The site's architecture flag as GET /site.json reports it (null = omitted).</summary>
    public bool? RelationshipInvoicingEnabled { get; set; } = true;

    public Dictionary<string, JsonObject> CustomersByReference { get; } = new();
    public List<(int CustomerId, JsonObject Subscription)> Subscriptions { get; } = new();

    public WriteFault CreateCustomerFault { get; set; }
    public WriteFault CreateSubscriptionFault { get; set; }
    public List<string> RejectMessages { get; } = new() { "A payment profile is required." };

    /// <summary>When set, POST /subscriptions.json waits for it before answering (to hold a request in flight).</summary>
    public TaskCompletionSource? SubscriptionGate { get; set; }
    public TaskCompletionSource SubscriptionPostArrived { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int CreateCustomerCalls;
    public int CreateSubscriptionCalls;
    public List<string> RequestLines { get; } = new();
    public List<string> CreateCustomerBodies { get; } = new();
    public List<string> CreateSubscriptionBodies { get; } = new();

    public FakeMaxio()
    {
        Products.Add(Product(1, "test-pro", "Test Pro", 29900));
        Products.Add(Product(2, "test-basic", "Test Basic", 2900));
        var archived = Product(3, "test-retired", "Retired", 100);
        archived["archived_at"] = "2024-01-01T00:00:00-05:00";
        Products.Add(archived);
    }

    public JsonObject Product(int id, string handle, string name, long cents) => new()
    {
        ["id"] = id,
        ["handle"] = handle,
        ["name"] = name,
        ["description"] = name + " plan",
        ["price_in_cents"] = cents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["require_credit_card"] = false,
        ["product_family"] = new JsonObject { ["handle"] = FamilyHandle, ["name"] = "Test family" },
    };

    /// <summary>Seeds a customer that exists in Maxio (e.g. created before the local store was reset).</summary>
    public int SeedCustomer(string reference, string email)
    {
        lock (_lock)
        {
            var id = ++_nextId;
            CustomersByReference[reference] = new JsonObject { ["id"] = id, ["reference"] = reference, ["email"] = email };
            return id;
        }
    }

    public JsonObject SeedSubscription(int customerId, string productHandle, string state = "active", string? reference = null)
    {
        lock (_lock)
        {
            var product = Products.First(p => (string?)p["handle"] == productHandle);
            var subscription = new JsonObject
            {
                ["id"] = ++_nextId,
                ["state"] = state,
                ["reference"] = reference,
                ["product_price_in_cents"] = product["price_in_cents"]!.GetValue<long>(),
                ["next_assessment_at"] = "2027-01-12T10:00:00-05:00",
                ["current_period_ends_at"] = "2027-01-12T10:00:00-05:00",
                ["created_at"] = "2026-12-12T10:00:00-05:00",
                ["product"] = JsonNode.Parse(product.ToJsonString()),
                ["customer"] = new JsonObject { ["id"] = customerId },
            };
            Subscriptions.Add((customerId, subscription));
            return subscription;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_lock)
        {
            RequestLines.Add($"{request.Method} {path}{request.RequestUri.Query}");
        }

        if (request.Method == HttpMethod.Get && path == "/site.json")
        {
            var site = new JsonObject { ["id"] = 1, ["subdomain"] = "test-site" };
            if (RelationshipInvoicingEnabled is bool enabled)
            {
                site["relationship_invoicing_enabled"] = enabled;
            }
            return Json(HttpStatusCode.OK, new JsonObject { ["site"] = site });
        }

        if (request.Method == HttpMethod.Get && path == $"/product_families/handle:{FamilyHandle}/products.json")
        {
            var page = int.Parse(query["page"] ?? "1");
            var perPage = int.Parse(query["per_page"] ?? "20");
            if (AlwaysFullProductPages)
            {
                var full = new JsonArray(Enumerable.Range(0, perPage)
                    .Select(i => (JsonNode)new JsonObject { ["product"] = Product(10_000 + page * perPage + i, $"bulk-{page}-{i}", "Bulk", 100) })
                    .ToArray());
                return Json(HttpStatusCode.OK, full);
            }
            var items = Products.Skip((page - 1) * perPage).Take(perPage)
                .Select(p => (JsonNode)new JsonObject { ["product"] = JsonNode.Parse(p.ToJsonString()) }).ToArray();
            return Json(HttpStatusCode.OK, new JsonArray(items));
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/product_families/", StringComparison.Ordinal))
        {
            return Text(HttpStatusCode.NotFound, "\"Not found\"");
        }

        if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
        {
            lock (_lock)
            {
                return CustomersByReference.TryGetValue(query["reference"] ?? "", out var customer)
                    ? Json(HttpStatusCode.OK, new JsonObject { ["customer"] = JsonNode.Parse(customer.ToJsonString()) })
                    : Text(HttpStatusCode.NotFound, "");
            }
        }

        if (request.Method == HttpMethod.Post && path == "/customers.json")
        {
            Interlocked.Increment(ref CreateCustomerCalls);
            lock (_lock) { CreateCustomerBodies.Add(body!); }
            if (CreateCustomerFault == WriteFault.DropBeforeCommit)
            {
                throw new HttpRequestException("connection reset (before commit)");
            }
            if (CreateCustomerFault == WriteFault.Reject422)
            {
                return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Email address: is invalid.") });
            }
            var customer = JsonNode.Parse(body!)!["customer"]!.AsObject();
            JsonObject created;
            lock (_lock)
            {
                created = new JsonObject
                {
                    ["id"] = ++_nextId,
                    ["reference"] = (string?)customer["reference"],
                    ["email"] = (string?)customer["email"],
                    ["first_name"] = (string?)customer["first_name"],
                    ["last_name"] = (string?)customer["last_name"],
                };
                CustomersByReference[(string)customer["reference"]!] = created;
            }
            if (CreateCustomerFault == WriteFault.DropAfterCommit)
            {
                throw new HttpRequestException("connection reset (after commit)");
            }
            return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = JsonNode.Parse(created.ToJsonString()) });
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/customers/", StringComparison.Ordinal) && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
        {
            var customerId = int.Parse(path.Split('/')[2]);
            lock (_lock)
            {
                var list = Subscriptions.Where(s => s.CustomerId == customerId)
                    .Select(s => (JsonNode)new JsonObject { ["subscription"] = JsonNode.Parse(s.Subscription.ToJsonString()) }).ToArray();
                return Json(HttpStatusCode.OK, new JsonArray(list));
            }
        }

        if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
        {
            Interlocked.Increment(ref CreateSubscriptionCalls);
            lock (_lock) { CreateSubscriptionBodies.Add(body!); }
            SubscriptionPostArrived.TrySetResult();
            if (SubscriptionGate is { } gate)
            {
                await gate.Task.WaitAsync(cancellationToken);
            }
            if (CreateSubscriptionFault == WriteFault.DropBeforeCommit)
            {
                throw new HttpRequestException("connection reset (before commit)");
            }
            if (CreateSubscriptionFault == WriteFault.Reject422)
            {
                return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray(RejectMessages.Select(m => (JsonNode)m).ToArray()) });
            }
            var requested = JsonNode.Parse(body!)!["subscription"]!.AsObject();
            var created = SeedSubscription(
                (int)requested["customer_id"]!,
                (string)requested["product_handle"]!,
                reference: (string?)requested["reference"]);
            if (CreateSubscriptionFault == WriteFault.DropAfterCommit)
            {
                throw new HttpRequestException("connection reset (after commit)");
            }
            return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = JsonNode.Parse(created.ToJsonString()) });
        }

        if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
        {
            lock (_lock)
            {
                var match = Subscriptions.FirstOrDefault(s => (string?)s.Subscription["reference"] == query["reference"]);
                return match.Subscription is null
                    ? Text(HttpStatusCode.NotFound, "")
                    : Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = JsonNode.Parse(match.Subscription.ToJsonString()) });
            }
        }

        return Text(HttpStatusCode.NotFound, $"FakeMaxio: no route for {request.Method} {path}");
    }

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode node) => new(status)
    {
        Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage Text(HttpStatusCode status, string text) => new(status)
    {
        Content = new StringContent(text, Encoding.UTF8, "application/json"),
    };
}
