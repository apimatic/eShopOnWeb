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
using System.Web;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// A small, stateful stand-in for the Maxio Advanced Billing API, plugged in as the primary handler of the
/// SDK's named HttpClient. It implements just the routes the subscription integration calls.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private int _nextCustomerId = 1000;
    private int _nextSubscriptionId = 5000;

    public const string FamilyHandle = "test-family";

    public sealed record Plan(int Id, string Handle, string Name, long PriceInCents, string Family = FamilyHandle);

    public sealed class Customer
    {
        public int Id { get; init; }
        public string Reference { get; init; } = "";
        public string Email { get; init; } = "";
    }

    public sealed class Sub
    {
        public int Id { get; init; }
        public int CustomerId { get; init; }
        public string ProductHandle { get; set; } = "";
        public string State { get; set; } = "active";
        public DateTimeOffset? CanceledAt { get; set; }
    }

    public List<Plan> Plans { get; } = new()
    {
        new Plan(1, "pro", "Pro Plan", 29900),
        new Plan(2, "basic", "Basic Plan", 2900),
    };

    public Dictionary<string, Customer> Customers { get; } = new(StringComparer.Ordinal);
    public Dictionary<int, Sub> Subscriptions { get; } = new();
    public List<string> Requests { get; } = new();
    public List<Uri> Uris { get; } = new();
    public List<string> CreateSubscriptionBodies { get; } = new();

    public int CreateCustomerCalls;
    public int CreateSubscriptionCalls;
    public int UpdateSubscriptionCalls;
    public int CancelSubscriptionCalls;

    /// <summary>Delay inside POST /subscriptions.json (widens race windows).</summary>
    public TimeSpan CreateSubscriptionDelay { get; set; } = TimeSpan.Zero;

    /// <summary>When set, POST /subscriptions.json commits the subscription and then drops the connection.</summary>
    public bool DropConnectionAfterCreateSubscription { get; set; }

    /// <summary>When set, answers POST /subscriptions.json with this status and body without creating anything.</summary>
    public (HttpStatusCode Status, string Body)? CreateSubscriptionFailure { get; set; }

    public bool RelationshipInvoicing { get; set; } = true;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
        var method = request.Method.Method;
        lock (_gate)
        {
            Requests.Add($"{method} {path}");
            Uris.Add(request.RequestUri);
        }

        if (method == "GET" && path == $"/product_families/handle:{FamilyHandle}/products.json")
        {
            var page = int.Parse(query["page"] ?? "1");
            var items = page == 1 ? Plans.Where(p => p.Family == FamilyHandle).Select(p => new JsonObject { ["product"] = ProductJson(p) }) : Enumerable.Empty<JsonObject>();
            return Json(HttpStatusCode.OK, new JsonArray(items.ToArray<JsonNode>()));
        }

        if (method == "GET" && path.StartsWith("/product_families/", StringComparison.Ordinal))
        {
            return Json(HttpStatusCode.NotFound, JsonValue.Create("Not Found"));
        }

        if (method == "GET" && path == "/site.json")
        {
            return Json(HttpStatusCode.OK, new JsonObject { ["site"] = new JsonObject { ["id"] = 1, ["subdomain"] = "test-site", ["relationship_invoicing_enabled"] = RelationshipInvoicing } });
        }

        if (method == "GET" && path == "/customers/lookup.json")
        {
            lock (_gate)
            {
                return Customers.TryGetValue(query["reference"] ?? "", out var c)
                    ? Json(HttpStatusCode.OK, new JsonObject { ["customer"] = CustomerJson(c) })
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        if (method == "POST" && path == "/customers.json")
        {
            var customer = JsonNode.Parse(body!)!["customer"]!;
            var reference = (string)customer["reference"]!;
            lock (_gate)
            {
                CreateCustomerCalls++;
                if (Customers.ContainsKey(reference))
                {
                    return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Reference must be unique") });
                }

                var c = new Customer { Id = _nextCustomerId++, Reference = reference, Email = (string)customer["email"]! };
                Customers[reference] = c;
                return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = CustomerJson(c) });
            }
        }

        if (method == "GET" && path == "/subscriptions.json")
        {
            var page = int.Parse(query["page"] ?? "1");
            var customerId = int.Parse(query["customer_id"] ?? "0");
            lock (_gate)
            {
                var items = page == 1
                    ? Subscriptions.Values.Where(s => s.CustomerId == customerId).Select(s => new JsonObject { ["subscription"] = SubscriptionJson(s) }).ToArray<JsonNode>()
                    : Array.Empty<JsonNode>();
                return Json(HttpStatusCode.OK, new JsonArray(items));
            }
        }

        if (method == "POST" && path == "/subscriptions.json")
        {
            lock (_gate)
            {
                CreateSubscriptionCalls++;
                CreateSubscriptionBodies.Add(body!);
            }

            if (CreateSubscriptionDelay > TimeSpan.Zero)
            {
                await Task.Delay(CreateSubscriptionDelay, cancellationToken);
            }

            if (CreateSubscriptionFailure is { } failure)
            {
                return new HttpResponseMessage(failure.Status) { Content = new StringContent(failure.Body, Encoding.UTF8, "application/json") };
            }

            var sub = JsonNode.Parse(body!)!["subscription"]!;
            Sub created;
            lock (_gate)
            {
                created = new Sub { Id = _nextSubscriptionId++, CustomerId = (int)sub["customer_id"]!, ProductHandle = (string)sub["product_handle"]! };
                Subscriptions[created.Id] = created;
            }

            if (DropConnectionAfterCreateSubscription)
            {
                throw new HttpRequestException("connection reset after the provider committed the write");
            }

            return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = SubscriptionJson(created) });
        }

        if (path.StartsWith("/subscriptions/", StringComparison.Ordinal) && path.EndsWith(".json", StringComparison.Ordinal)
            && int.TryParse(path["/subscriptions/".Length..^".json".Length], out var id))
        {
            lock (_gate)
            {
                if (!Subscriptions.TryGetValue(id, out var s))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                switch (method)
                {
                    case "GET":
                        return Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = SubscriptionJson(s) });
                    case "PUT":
                        UpdateSubscriptionCalls++;
                        s.ProductHandle = (string)JsonNode.Parse(body!)!["subscription"]!["product_handle"]!;
                        return Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = SubscriptionJson(s) });
                    case "DELETE":
                        CancelSubscriptionCalls++;
                        if (s.State == "canceled")
                        {
                            return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("The subscription is already canceled") });
                        }

                        s.State = "canceled";
                        s.CanceledAt = DateTimeOffset.UtcNow;
                        return Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = SubscriptionJson(s) });
                }
            }
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent($"FakeMaxio: no route for {method} {path}") };
    }

    public Sub AddSubscription(int customerId, string productHandle, string state = "active")
    {
        lock (_gate)
        {
            var s = new Sub { Id = _nextSubscriptionId++, CustomerId = customerId, ProductHandle = productHandle, State = state };
            Subscriptions[s.Id] = s;
            return s;
        }
    }

    public Customer AddCustomer(string reference)
    {
        lock (_gate)
        {
            var c = new Customer { Id = _nextCustomerId++, Reference = reference, Email = "someone@example.com" };
            Customers[reference] = c;
            return c;
        }
    }

    private JsonObject ProductJson(Plan p) => new()
    {
        ["id"] = p.Id,
        ["handle"] = p.Handle,
        ["name"] = p.Name,
        ["price_in_cents"] = p.PriceInCents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["product_family"] = new JsonObject { ["handle"] = p.Family },
    };

    private JsonObject CustomerJson(Customer c) => new()
    {
        ["id"] = c.Id,
        ["reference"] = c.Reference,
        ["email"] = c.Email,
        ["first_name"] = "x",
        ["last_name"] = "y",
    };

    private JsonObject SubscriptionJson(Sub s)
    {
        var plan = Plans.FirstOrDefault(p => p.Handle == s.ProductHandle) ?? new Plan(99, s.ProductHandle, s.ProductHandle, 0, "another-family");
        var customer = Customers.Values.FirstOrDefault(c => c.Id == s.CustomerId);
        return new JsonObject
        {
            ["id"] = s.Id,
            ["state"] = s.State,
            ["product_price_in_cents"] = plan.PriceInCents,
            ["currency"] = "USD",
            ["next_assessment_at"] = "2027-01-30T00:00:00Z",
            ["current_period_ends_at"] = "2027-01-30T00:00:00Z",
            ["canceled_at"] = s.CanceledAt?.ToString("O"),
            ["customer"] = new JsonObject { ["id"] = s.CustomerId, ["reference"] = customer?.Reference },
            ["product"] = ProductJson(plan),
        };
    }

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode node) =>
        new(status) { Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json") };
}
