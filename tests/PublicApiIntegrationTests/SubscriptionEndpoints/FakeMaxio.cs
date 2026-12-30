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
/// An in-memory stand-in for the Maxio endpoints the subscription feature uses, plugged in as the primary
/// handler of the SDK's named HttpClient. It keeps state like the real service (one customer per reference,
/// "already canceled" refusals, ...) and lets a test inject faults.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _lock = new();
    private int _nextId = 1000;

    public string Family { get; set; } = "test-family";
    public bool RelationshipInvoicing { get; set; } = true;
    public TimeSpan WriteDelay { get; set; } = TimeSpan.Zero;

    public List<(string Handle, string Name, long PriceInCents, string Family)> Products { get; } = new()
    {
        ("eshop-pro", "Pro Plan", 29900, "test-family"),
        ("basic-plan", "Basic Plan", 2900, "test-family"),
        ("other-shop-plan", "Other", 100, "some-other-family"),
    };

    public Dictionary<int, (string Reference, string Email)> Customers { get; } = new();
    public Dictionary<int, FakeSubscription> Subscriptions { get; } = new();

    public int CreateCustomerCalls;
    public int CreateSubscriptionCalls;
    public int MigrateCalls;
    public int CancelCalls;
    public List<string> CreateSubscriptionBodies { get; } = new();

    /// <summary>Runs after the fake has applied a request; return a response (or throw) to replace the normal answer.</summary>
    public Func<HttpRequestMessage, int, HttpResponseMessage?>? AfterApply { get; set; }

    public sealed class FakeSubscription
    {
        public int Id;
        public int CustomerId;
        public string Handle = "";
        public string State = "active";
        public DateTimeOffset CreatedAt;
    }

    public int SeedCustomer(string reference, string email)
    {
        lock (_lock)
        {
            var id = ++_nextId;
            Customers[id] = (reference, email);
            return id;
        }
    }

    public int SeedSubscription(int customerId, string handle, string state = "active")
    {
        lock (_lock)
        {
            var id = ++_nextId;
            Subscriptions[id] = new FakeSubscription { Id = id, CustomerId = customerId, Handle = handle, State = state, CreatedAt = DateTimeOffset.UtcNow };
            return id;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        var path = request.RequestUri!.AbsolutePath;
        var method = request.Method;
        var isWrite = method != HttpMethod.Get;
        if (isWrite && WriteDelay > TimeSpan.Zero)
            await Task.Delay(WriteDelay, ct);

        HttpResponseMessage response;
        int call;
        lock (_lock)
        {
            (response, call) = Apply(method, path, request.RequestUri.Query, body);
        }

        var replaced = AfterApply?.Invoke(request, call);
        return replaced ?? response;
    }

    private (HttpResponseMessage, int) Apply(HttpMethod method, string path, string query, string? body)
    {
        Match m;
        if (method == HttpMethod.Get && path == "/site.json")
            return (Json(200, new JsonObject { ["site"] = new JsonObject { ["id"] = 1, ["relationship_invoicing_enabled"] = RelationshipInvoicing } }), 0);

        if (method == HttpMethod.Get && (m = Regex.Match(path, "^/product_families/(.+)/products.json$")).Success)
        {
            var familyId = Uri.UnescapeDataString(m.Groups[1].Value);
            if (familyId != "handle:" + Family) return (Json(404, JsonValue.Create("Not Found")!), 0);
            var page = int.Parse(QueryValue(query, "page") ?? "1");
            var items = page == 1
                ? Products.Where(p => p.Family == Family).Select(p => (JsonNode)new JsonObject { ["product"] = ProductJson(p.Handle) })
                : Enumerable.Empty<JsonNode>();
            return (Json(200, new JsonArray(items.ToArray())), 0);
        }

        if (method == HttpMethod.Get && path == "/customers/lookup.json")
        {
            var reference = QueryValue(query, "reference");
            var hit = Customers.FirstOrDefault(c => c.Value.Reference == reference);
            return hit.Key == 0
                ? (Json(404, new JsonObject { ["errors"] = new JsonArray("Not Found") }), 0)
                : (Json(200, new JsonObject { ["customer"] = CustomerJson(hit.Key) }), 0);
        }

        if (method == HttpMethod.Post && path == "/customers.json")
        {
            var call = ++CreateCustomerCalls;
            var c = JsonNode.Parse(body!)!["customer"]!;
            var reference = (string?)c["reference"];
            if (Customers.Any(x => x.Value.Reference == reference))
                return (Json(422, new JsonObject { ["errors"] = new JsonArray("Reference must be unique") }), call);
            var id = ++_nextId;
            Customers[id] = (reference!, (string)c["email"]!);
            return (Json(201, new JsonObject { ["customer"] = CustomerJson(id) }), call);
        }

        if (method == HttpMethod.Get && (m = Regex.Match(path, @"^/customers/(\d+)/subscriptions.json$")).Success)
        {
            var customerId = int.Parse(m.Groups[1].Value);
            var subs = Subscriptions.Values.Where(s => s.CustomerId == customerId)
                .Select(s => (JsonNode)new JsonObject { ["subscription"] = SubscriptionJson(s) }).ToArray();
            return (Json(200, new JsonArray(subs)), 0);
        }

        if (method == HttpMethod.Post && path == "/subscriptions.json")
        {
            var call = ++CreateSubscriptionCalls;
            CreateSubscriptionBodies.Add(body!);
            var s = JsonNode.Parse(body!)!["subscription"]!;
            var handle = (string?)s["product_handle"];
            var customerId = (int?)s["customer_id"];
            if (s["payment_collection_method"] is null)
                return (Json(422, new JsonObject { ["errors"] = new JsonArray("No payment method was on file for the $299.00 balance") }), call);
            if (Products.All(p => p.Handle != handle) || customerId is null || !Customers.ContainsKey(customerId.Value))
                return (Json(422, new JsonObject { ["errors"] = new JsonArray("Product or customer is invalid") }), call);
            var sub = new FakeSubscription { Id = ++_nextId, CustomerId = customerId.Value, Handle = handle!, CreatedAt = DateTimeOffset.UtcNow };
            Subscriptions[sub.Id] = sub;
            return (Json(201, new JsonObject { ["subscription"] = SubscriptionJson(sub) }), call);
        }

        if ((m = Regex.Match(path, @"^/subscriptions/(\d+)(/migrations)?.json$")).Success)
        {
            var id = int.Parse(m.Groups[1].Value);
            if (!Subscriptions.TryGetValue(id, out var sub))
                return (Json(404, new JsonObject { ["errors"] = new JsonArray("Not Found") }), 0);

            if (method == HttpMethod.Get && !m.Groups[2].Success)
                return (Json(200, new JsonObject { ["subscription"] = SubscriptionJson(sub) }), 0);

            if (method == HttpMethod.Post && m.Groups[2].Success)
            {
                var call = ++MigrateCalls;
                var handle = (string?)JsonNode.Parse(body!)!["migration"]!["product_handle"];
                if (sub.State is not ("active" or "trialing"))
                    return (Json(422, new JsonObject { ["errors"] = new JsonArray("Subscription must be active") }), call);
                if (sub.Handle == handle)
                    return (Json(422, new JsonObject { ["errors"] = new JsonArray("Subscription is already on that product") }), call);
                sub.Handle = handle!;
                return (Json(200, new JsonObject { ["subscription"] = SubscriptionJson(sub) }), call);
            }

            if (method == HttpMethod.Delete)
            {
                var call = ++CancelCalls;
                if (sub.State == "canceled")
                    return (Json(422, new JsonObject { ["errors"] = new JsonArray("The subscription is already canceled") }), call);
                sub.State = "canceled";
                return (Json(200, new JsonObject { ["subscription"] = SubscriptionJson(sub) }), call);
            }
        }

        return (Json(404, new JsonObject { ["errors"] = new JsonArray($"fake: no route {method} {path}") }), 0);
    }

    private JsonObject ProductJson(string handle)
    {
        var p = Products.Single(x => x.Handle == handle);
        return new JsonObject
        {
            ["id"] = Math.Abs(handle.GetHashCode() % 100000),
            ["handle"] = p.Handle,
            ["name"] = p.Name,
            ["price_in_cents"] = p.PriceInCents,
            ["interval"] = 1,
            ["interval_unit"] = "month",
            ["require_credit_card"] = false,
            ["product_family"] = new JsonObject { ["handle"] = p.Family },
        };
    }

    private JsonObject CustomerJson(int id) => new()
    {
        ["id"] = id,
        ["reference"] = Customers[id].Reference,
        ["email"] = Customers[id].Email,
        ["first_name"] = "Test",
        ["last_name"] = "User",
    };

    private JsonObject SubscriptionJson(FakeSubscription s) => new()
    {
        ["id"] = s.Id,
        ["state"] = s.State,
        ["created_at"] = s.CreatedAt.ToString("O"),
        ["current_period_ends_at"] = s.CreatedAt.AddMonths(1).ToString("O"),
        ["next_assessment_at"] = s.CreatedAt.AddMonths(1).ToString("O"),
        ["product_price_in_cents"] = Products.Single(p => p.Handle == s.Handle).PriceInCents,
        ["product"] = ProductJson(s.Handle),
        ["customer"] = CustomerJson(s.CustomerId),
    };

    private static string? QueryValue(string query, string key)
    {
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=', 2);
            if (Uri.UnescapeDataString(kv[0]) == key) return kv.Length > 1 ? Uri.UnescapeDataString(kv[1]) : "";
        }
        return null;
    }

    public static HttpResponseMessage Json(int status, JsonNode node) =>
        new((HttpStatusCode)status) { Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json") };
}
