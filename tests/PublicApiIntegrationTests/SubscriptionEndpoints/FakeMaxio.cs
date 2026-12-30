using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// An in-memory stand-in for the Maxio endpoints the subscription integration uses, plugged in as the
/// primary handler of the SDK's HttpClient. Speaks Maxio's wire format (snake_case JSON); records every request.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    public const string FamilyHandle = "test-family";

    private readonly object _lock = new();
    private int _nextId = 1000;

    public List<(string Handle, string Name, long PriceInCents, bool Archived)> Products { get; } = new()
    {
        ("silver", "Silver", 1000, false),
        ("gold", "Gold", 5000, false),
        ("retired", "Retired", 100, true),
    };

    public ConcurrentDictionary<int, JsonObject> Customers { get; } = new();
    public ConcurrentDictionary<int, (int CustomerId, string ProductHandle, string State)> Subscriptions { get; } = new();

    public ConcurrentQueue<(HttpMethod Method, string Path, string? Body)> Requests { get; } = new();

    public int CreateCustomerCalls;
    public int CreateSubscriptionCalls;
    public int MigrateCalls;
    public int CancelCalls;

    /// <summary>Delay applied inside POST /subscriptions.json, to make concurrent requests overlap.</summary>
    public TimeSpan CreateSubscriptionDelay { get; set; } = TimeSpan.Zero;

    /// <summary>The next subscription create commits, then the connection drops before the response.</summary>
    public bool DropConnectionAfterNextSubscriptionCreate { get; set; }

    /// <summary>The next subscription create is declined with this 422 message.</summary>
    public string? DeclineNextSubscriptionCreate { get; set; }

    /// <summary>The next cancel commits, then answers 422 "already canceled" (as a resend after a landed DELETE would).</summary>
    public bool AnswerAlreadyCanceledAfterNextCancel { get; set; }

    public int CountRequests(HttpMethod method, string pathPrefix) =>
        Requests.Count(r => r.Method == method && r.Path.StartsWith(pathPrefix, StringComparison.Ordinal));

    public int AddSubscription(int customerId, string productHandle, string state = "active")
    {
        var id = Interlocked.Increment(ref _nextId);
        Subscriptions[id] = (customerId, productHandle, state);
        return id;
    }

    public int AddCustomer(string reference, string email = "someone@example.com")
    {
        var id = Interlocked.Increment(ref _nextId);
        Customers[id] = new JsonObject { ["id"] = id, ["reference"] = reference, ["email"] = email };
        return id;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        Requests.Enqueue((request.Method, path, body));
        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
        var segments = path.Trim('/').Split('/');

        // GET /site.json
        if (request.Method == HttpMethod.Get && path == "/site.json")
            return Json(HttpStatusCode.OK, new JsonObject { ["site"] = new JsonObject { ["id"] = 1, ["subdomain"] = "test-site", ["relationship_invoicing_enabled"] = true } });

        // GET /product_families/handle:{family}/products.json
        if (request.Method == HttpMethod.Get && segments.Length == 3 && segments[0] == "product_families" && segments[2] == "products.json")
        {
            if (segments[1] != "handle:" + FamilyHandle)
                return Json(HttpStatusCode.NotFound, JsonValue.Create("Not Found")!);
            var page = int.Parse(query["page"] ?? "1");
            var perPage = int.Parse(query["per_page"] ?? "20");
            var includeArchived = query["include_archived"] == "true";
            var items = Products.Where(p => includeArchived || !p.Archived).Skip((page - 1) * perPage).Take(perPage)
                .Select(p => (JsonNode)new JsonObject { ["product"] = ProductJson(p.Handle) });
            return Json(HttpStatusCode.OK, new JsonArray(items.ToArray()));
        }

        // GET /customers/lookup.json?reference=
        if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
        {
            var customer = Customers.Values.FirstOrDefault(c => (string?)c["reference"] == query["reference"]);
            return customer is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") }
                : Json(HttpStatusCode.OK, new JsonObject { ["customer"] = customer.DeepClone() });
        }

        // POST /customers.json
        if (request.Method == HttpMethod.Post && path == "/customers.json")
        {
            Interlocked.Increment(ref CreateCustomerCalls);
            var input = JsonNode.Parse(body!)!["customer"]!;
            var reference = (string?)input["reference"];
            lock (_lock)
            {
                if (reference is not null && Customers.Values.Any(c => (string?)c["reference"] == reference))
                    return Json((HttpStatusCode)422, new JsonObject { ["errors"] = new JsonArray("Reference: must be unique - that value has been taken.") });
                var id = AddCustomer(reference ?? "", (string?)input["email"] ?? "");
                return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = Customers[id].DeepClone() });
            }
        }

        // GET /customers/{id}/subscriptions.json
        if (request.Method == HttpMethod.Get && segments.Length == 3 && segments[0] == "customers" && segments[2] == "subscriptions.json")
        {
            var customerId = int.Parse(segments[1]);
            var rows = Subscriptions.Where(s => s.Value.CustomerId == customerId)
                .Select(s => (JsonNode)new JsonObject { ["subscription"] = SubscriptionJson(s.Key) });
            return Json(HttpStatusCode.OK, new JsonArray(rows.ToArray()));
        }

        // POST /subscriptions.json
        if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
        {
            Interlocked.Increment(ref CreateSubscriptionCalls);
            if (CreateSubscriptionDelay > TimeSpan.Zero)
                await Task.Delay(CreateSubscriptionDelay, ct);
            if (DeclineNextSubscriptionCreate is { } reason)
            {
                DeclineNextSubscriptionCreate = null;
                return Json((HttpStatusCode)422, new JsonObject { ["errors"] = new JsonArray(reason) });
            }
            var input = JsonNode.Parse(body!)!["subscription"]!;
            var id = AddSubscription((int)input["customer_id"]!, (string)input["product_handle"]!);
            if (DropConnectionAfterNextSubscriptionCreate)
            {
                DropConnectionAfterNextSubscriptionCreate = false;
                throw new HttpRequestException("connection reset by peer (simulated)");
            }
            return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = SubscriptionJson(id) });
        }

        // GET|DELETE /subscriptions/{id}.json
        if (segments.Length == 2 && segments[0] == "subscriptions" && segments[1].EndsWith(".json", StringComparison.Ordinal))
        {
            var id = int.Parse(segments[1][..^5]);
            if (!Subscriptions.TryGetValue(id, out var sub))
                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") };

            if (request.Method == HttpMethod.Get)
                return Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = SubscriptionJson(id) });

            if (request.Method == HttpMethod.Delete)
            {
                Interlocked.Increment(ref CancelCalls);
                if (sub.State == "canceled")
                    return Json((HttpStatusCode)422, new JsonObject { ["errors"] = new JsonArray("The subscription is already canceled") });
                Subscriptions[id] = sub with { State = "canceled" };
                if (AnswerAlreadyCanceledAfterNextCancel)
                {
                    AnswerAlreadyCanceledAfterNextCancel = false;
                    return Json((HttpStatusCode)422, new JsonObject { ["errors"] = new JsonArray("The subscription is already canceled") });
                }
                return Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = SubscriptionJson(id) });
            }
        }

        // POST /subscriptions/{id}/migrations.json
        if (request.Method == HttpMethod.Post && segments.Length == 3 && segments[0] == "subscriptions" && segments[2] == "migrations.json")
        {
            Interlocked.Increment(ref MigrateCalls);
            var id = int.Parse(segments[1]);
            var sub = Subscriptions[id];
            var target = (string)JsonNode.Parse(body!)!["migration"]!["product_handle"]!;
            if (sub.ProductHandle == target)
                return Json((HttpStatusCode)422, new JsonObject { ["errors"] = new JsonArray("The subscription is already on that product.") });
            Subscriptions[id] = sub with { ProductHandle = target };
            return Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = SubscriptionJson(id) });
        }

        return new HttpResponseMessage(HttpStatusCode.NotImplemented) { Content = new StringContent($"FakeMaxio: no route for {request.Method} {path}") };
    }

    private JsonObject ProductJson(string handle)
    {
        var p = Products.First(x => x.Handle == handle);
        var json = new JsonObject
        {
            ["id"] = Math.Abs(handle.GetHashCode() % 100000),
            ["handle"] = p.Handle,
            ["name"] = p.Name,
            ["price_in_cents"] = p.PriceInCents,
            ["interval"] = 1,
            ["interval_unit"] = "month",
            ["product_family"] = new JsonObject { ["handle"] = FamilyHandle },
        };
        if (p.Archived)
            json["archived_at"] = "2026-01-01T00:00:00-05:00";
        return json;
    }

    private JsonObject SubscriptionJson(int id)
    {
        var s = Subscriptions[id];
        var live = s.State != "canceled";
        return new JsonObject
        {
            ["id"] = id,
            ["state"] = s.State,
            ["product"] = ProductJson(s.ProductHandle),
            ["product_price_in_cents"] = Products.First(x => x.Handle == s.ProductHandle).PriceInCents,
            ["currency"] = "USD",
            ["current_period_ends_at"] = "2027-01-30T11:50:14-05:00",
            ["next_assessment_at"] = "2027-01-30T11:50:14-05:00",
            ["activated_at"] = "2026-12-30T11:50:14-05:00",
            ["canceled_at"] = live ? null : "2026-12-31T09:00:00-05:00",
            ["customer"] = Customers.TryGetValue(s.CustomerId, out var c) ? c.DeepClone() : null,
        };
    }

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode node) => new(status)
    {
        Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json"),
    };
}
