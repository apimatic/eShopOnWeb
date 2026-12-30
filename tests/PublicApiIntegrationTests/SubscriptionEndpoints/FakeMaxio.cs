using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// A stateful, in-memory stand-in for the Maxio routes the billing service calls, plugged in at the SDK's
/// HttpClient seam. Records every request so tests can count provider writes.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private int _nextId = 1000;

    public List<(string Method, string Path)> Calls { get; } = new();
    public List<JsonObject> Products { get; } = new();
    public List<FakeCustomer> Customers { get; } = new();
    public List<FakeSubscription> Subscriptions { get; } = new();
    public bool RelationshipInvoicing { get; set; } = true;
    public TimeSpan WriteDelay { get; set; } = TimeSpan.Zero;

    /// <summary>Runs before routing; return a response (or throw) to inject a failure. The request is already recorded.</summary>
    public Func<HttpRequestMessage, string, HttpResponseMessage?>? Intercept { get; set; }

    /// <summary>Runs after a successful write has been applied, to simulate "it landed but the answer was lost".</summary>
    public Func<HttpRequestMessage, string, HttpResponseMessage?>? AfterWrite { get; set; }

    public sealed class FakeCustomer
    {
        public int Id { get; init; }
        public string? Reference { get; init; }
        public string Email { get; init; } = "";
    }

    public sealed class FakeSubscription
    {
        public int Id { get; init; }
        public int CustomerId { get; init; }
        public string? Reference { get; init; }
        public string ProductHandle { get; set; } = "";
        public string State { get; set; } = "active";
        public string? CollectionMethod { get; init; }
        public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    }

    public static FakeMaxio WithCatalog()
    {
        var fake = new FakeMaxio();
        fake.AddProduct("eshop-pro", "Pro Plan", 29900);
        fake.AddProduct("basic-plan", "Basic Plan", 2900);
        fake.AddProduct("card-plan", "Card Plan", 500, requireCard: true);
        fake.AddProduct("old-plan", "Old Plan", 100, archived: true);
        return fake;
    }

    public void AddProduct(string handle, string name, long priceInCents, bool requireCard = false, bool archived = false)
    {
        Products.Add(new JsonObject
        {
            ["id"] = Interlocked.Increment(ref _nextId),
            ["handle"] = handle,
            ["name"] = name,
            ["price_in_cents"] = priceInCents,
            ["interval"] = 1,
            ["interval_unit"] = "month",
            ["require_credit_card"] = requireCard,
            ["archived_at"] = archived ? "2024-01-01T00:00:00Z" : null,
        });
    }

    public FakeCustomer AddCustomer(string reference)
    {
        var customer = new FakeCustomer { Id = Interlocked.Increment(ref _nextId), Reference = reference, Email = "x@example.com" };
        lock (_gate) Customers.Add(customer);
        return customer;
    }

    public FakeSubscription AddSubscription(FakeCustomer customer, string handle, string state = "active", string? reference = null)
    {
        var sub = new FakeSubscription
        {
            Id = Interlocked.Increment(ref _nextId), CustomerId = customer.Id, ProductHandle = handle, State = state,
            Reference = reference,
        };
        lock (_gate) Subscriptions.Add(sub);
        return sub;
    }

    public int Count(string method, string pathPrefix)
    {
        lock (_gate) return Calls.Count(c => c.Method == method && c.Path.StartsWith(pathPrefix, StringComparison.Ordinal));
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_gate) Calls.Add((request.Method.Method, path));

        if (Intercept?.Invoke(request, body ?? "") is { } injected)
            return injected;

        var isWrite = request.Method != HttpMethod.Get;
        if (isWrite && WriteDelay > TimeSpan.Zero)
            await Task.Delay(WriteDelay, cancellationToken);

        var response = Route(request, path, body);
        if (isWrite && (int)response.StatusCode < 300 && AfterWrite?.Invoke(request, body ?? "") is { } replaced)
            return replaced;
        return response;
    }

    private HttpResponseMessage Route(HttpRequestMessage request, string path, string? body)
    {
        lock (_gate)
        {
            var method = request.Method.Method;
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query);
            Match m;

            if (method == "GET" && path == "/site.json")
                return Json(200, new JsonObject { ["site"] = new JsonObject { ["id"] = 1, ["subdomain"] = "fake", ["relationship_invoicing_enabled"] = RelationshipInvoicing } });

            if (method == "GET" && (m = Regex.Match(path, "^/product_families/(.+)/products.json$")).Success)
            {
                if (Uri.UnescapeDataString(m.Groups[1].Value) != "handle:test-family")
                    return Json(404, JsonValue.Create("Not found")!);
                var page = int.Parse(query["page"] ?? "1");
                var perPage = int.Parse(query["per_page"] ?? "20");
                var items = Products.Skip((page - 1) * perPage).Take(perPage)
                    .Select(p => (JsonNode)new JsonObject { ["product"] = p.DeepClone() }).ToArray();
                return Json(200, new JsonArray(items));
            }

            if (method == "GET" && path == "/customers/lookup.json")
            {
                var customer = Customers.FirstOrDefault(c => c.Reference == query["reference"]);
                return customer is null ? Empty(404) : Json(200, new JsonObject { ["customer"] = CustomerJson(customer) });
            }

            if (method == "POST" && path == "/customers.json")
            {
                var c = JsonNode.Parse(body!)!["customer"]!;
                var reference = (string?)c["reference"];
                if (reference is not null && Customers.Any(x => x.Reference == reference))
                    return Json(422, new JsonObject { ["errors"] = new JsonArray("Reference: must be unique - that value has been taken.") });
                var created = new FakeCustomer { Id = Interlocked.Increment(ref _nextId), Reference = reference, Email = (string)c["email"]! };
                Customers.Add(created);
                return Json(201, new JsonObject { ["customer"] = CustomerJson(created) });
            }

            if (method == "GET" && (m = Regex.Match(path, @"^/customers/(\d+)/subscriptions.json$")).Success)
            {
                var id = int.Parse(m.Groups[1].Value);
                var items = Subscriptions.Where(s => s.CustomerId == id)
                    .Select(s => (JsonNode)new JsonObject { ["subscription"] = SubscriptionJson(s) }).ToArray();
                return Json(200, new JsonArray(items));
            }

            if (method == "POST" && path == "/subscriptions.json")
            {
                var s = JsonNode.Parse(body!)!["subscription"]!;
                var reference = (string?)s["reference"];
                if (reference is not null && Subscriptions.Any(x => x.Reference == reference))
                    return Json(422, new JsonObject { ["errors"] = new JsonArray("Reference: must be unique - that value has been taken.") });
                var collection = (string?)s["payment_collection_method"];
                if (collection is null or "automatic")
                    return Json(422, new JsonObject { ["errors"] = new JsonArray("No payment method was on file for the balance") });
                var handle = (string)s["product_handle"]!;
                var sub = new FakeSubscription
                {
                    Id = Interlocked.Increment(ref _nextId), CustomerId = (int)s["customer_id"]!, Reference = reference,
                    ProductHandle = handle, CollectionMethod = collection,
                };
                Subscriptions.Add(sub);
                return Json(201, new JsonObject { ["subscription"] = SubscriptionJson(sub) });
            }

            if (method == "GET" && path == "/subscriptions/lookup.json")
            {
                var sub = Subscriptions.FirstOrDefault(s => s.Reference == query["reference"]);
                return sub is null ? Empty(404) : Json(200, new JsonObject { ["subscription"] = SubscriptionJson(sub) });
            }

            if ((m = Regex.Match(path, @"^/subscriptions/(\d+).json$")).Success)
            {
                var sub = Subscriptions.FirstOrDefault(s => s.Id == int.Parse(m.Groups[1].Value));
                if (sub is null)
                    return Empty(404);
                switch (method)
                {
                    case "GET":
                        return Json(200, new JsonObject { ["subscription"] = SubscriptionJson(sub) });
                    case "PUT":
                        var handle = (string?)JsonNode.Parse(body!)!["subscription"]?["product_handle"];
                        if (handle is not null) sub.ProductHandle = handle;
                        return Json(200, new JsonObject { ["subscription"] = SubscriptionJson(sub) });
                    case "DELETE":
                        if (sub.State == "canceled")
                            return Json(422, new JsonObject { ["errors"] = new JsonArray("The subscription is already canceled") });
                        sub.State = "canceled";
                        return Json(200, new JsonObject { ["subscription"] = SubscriptionJson(sub) });
                }
            }

            return Empty(500);
        }
    }

    private static JsonObject CustomerJson(FakeCustomer c) => new()
    {
        ["id"] = c.Id, ["reference"] = c.Reference, ["email"] = c.Email, ["first_name"] = "x", ["last_name"] = "y",
    };

    private JsonObject SubscriptionJson(FakeSubscription s)
    {
        var product = Products.First(p => (string)p["handle"]! == s.ProductHandle).DeepClone();
        var customer = Customers.First(c => c.Id == s.CustomerId);
        return new JsonObject
        {
            ["id"] = s.Id,
            ["state"] = s.State,
            ["reference"] = s.Reference,
            ["product_price_in_cents"] = (long)product["price_in_cents"]!,
            ["current_period_ends_at"] = s.CreatedAt.AddMonths(1).ToString("O"),
            ["created_at"] = s.CreatedAt.ToString("O"),
            ["canceled_at"] = s.State == "canceled" ? DateTimeOffset.UtcNow.ToString("O") : null,
            ["payment_collection_method"] = s.CollectionMethod,
            ["product"] = product,
            ["customer"] = CustomerJson(customer),
        };
    }

    public static HttpResponseMessage Json(int status, JsonNode node) => new((HttpStatusCode)status)
    {
        Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json"),
    };

    public static HttpResponseMessage Empty(int status) => new((HttpStatusCode)status)
    {
        Content = new StringContent("", Encoding.UTF8, "application/json"),
    };
}
