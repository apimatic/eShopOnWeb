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

namespace Microsoft.eShopWeb.Tests.Shared;

/// <summary>
/// A small, stateful, in-memory stand-in for the Maxio Advanced Billing endpoints the subscription
/// integration calls. It sits under the SDK at the HttpClient seam, so the real SDK (serialization,
/// error typing, retries) runs against it. Thread-safe; it records every request it receives.
/// </summary>
public sealed class FakeMaxioHandler : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly List<FakeProduct> _products = new();
    private readonly List<FakeCustomer> _customers = new();
    private readonly List<FakeSubscription> _subscriptions = new();
    private int _nextId = 1000;

    public string FamilyHandle { get; }

    /// <summary>"METHOD /path" of every request received, in order.</summary>
    public List<string> Requests { get; } = new();

    /// <summary>JSON bodies of write requests, keyed like <see cref="Requests"/>.</summary>
    public List<(string Request, string Body)> WriteBodies { get; } = new();

    /// <summary>When set and it returns a response, that response is sent instead of the fake's own behaviour.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Override { get; set; }

    /// <summary>"METHOD /path" of requests that are applied and then fail as a dropped connection.</summary>
    public HashSet<string> DropAfterApplying { get; } = new();

    /// <summary>Delay before each write is applied — widens race windows in concurrency tests.</summary>
    public TimeSpan WriteDelay { get; set; } = TimeSpan.Zero;

    public FakeMaxioHandler(string familyHandle = "test-family") => FamilyHandle = familyHandle;

    public FakeMaxioHandler WithProduct(string handle, string name, long priceInCents, bool requireCreditCard = false, bool archived = false)
    {
        lock (_gate) _products.Add(new FakeProduct(NextId(), handle, name, priceInCents, requireCreditCard, archived));
        return this;
    }

    public FakeCustomer AddCustomer(string reference, string email)
    {
        lock (_gate)
        {
            var customer = new FakeCustomer(NextId(), reference, email);
            _customers.Add(customer);
            return customer;
        }
    }

    public FakeSubscription AddSubscription(int customerId, string productHandle, string state = "active", string? reference = null)
    {
        lock (_gate)
        {
            var subscription = new FakeSubscription(NextId(), customerId, productHandle, reference) { State = state };
            _subscriptions.Add(subscription);
            return subscription;
        }
    }

    public IReadOnlyList<FakeCustomer> Customers { get { lock (_gate) return _customers.ToList(); } }
    public IReadOnlyList<FakeSubscription> Subscriptions { get { lock (_gate) return _subscriptions.ToList(); } }

    public int Count(string methodAndPathPrefix)
    {
        lock (_gate) return Requests.Count(r => r.StartsWith(methodAndPathPrefix, StringComparison.Ordinal));
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        var key = $"{request.Method.Method} {path}";
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_gate)
        {
            Requests.Add(key);
            if (request.Method != HttpMethod.Get) WriteBodies.Add((key, body ?? string.Empty));
        }

        if (Override?.Invoke(request) is { } overridden) return overridden;

        if (request.Method != HttpMethod.Get && WriteDelay > TimeSpan.Zero)
            await Task.Delay(WriteDelay, cancellationToken);

        HttpResponseMessage response;
        lock (_gate) response = Route(request.Method, path, request.RequestUri.Query, body);

        if (DropAfterApplying.Contains(key))
            throw new HttpRequestException("Simulated connection reset after the provider applied the request.");
        return response;
    }

    private HttpResponseMessage Route(HttpMethod method, string path, string query, string? body)
    {
        var segments = path.Trim('/').Split('/');
        var q = ParseQuery(query);

        // GET /product_families/{id}/products.json
        if (method == HttpMethod.Get && segments is ["product_families", var family, "products.json"])
        {
            if (family != "handle:" + FamilyHandle) return Json(HttpStatusCode.NotFound, "\"Not Found\"");
            var page = int.Parse(q.GetValueOrDefault("page", "1"));
            var perPage = int.Parse(q.GetValueOrDefault("per_page", "20"));
            var visible = q.GetValueOrDefault("include_archived") == "true" ? _products : _products.Where(p => !p.Archived).ToList();
            var items = new JsonArray(visible.Skip((page - 1) * perPage).Take(perPage)
                .Select(p => (JsonNode)new JsonObject { ["product"] = p.ToJson() }).ToArray());
            return Json(HttpStatusCode.OK, items.ToJsonString());
        }

        // GET /customers/lookup.json?reference=
        if (method == HttpMethod.Get && path == "/customers/lookup.json")
        {
            var customer = _customers.FirstOrDefault(c => c.Reference == q.GetValueOrDefault("reference"));
            return customer is null
                ? Json(HttpStatusCode.NotFound, "{\"errors\":[\"Not Found\"]}")
                : Json(HttpStatusCode.OK, new JsonObject { ["customer"] = customer.ToJson() }.ToJsonString());
        }

        // POST /customers.json
        if (method == HttpMethod.Post && path == "/customers.json")
        {
            var c = JsonNode.Parse(body!)!["customer"]!;
            var reference = (string?)c["reference"];
            if (reference is not null && _customers.Any(x => x.Reference == reference))
                return Json(HttpStatusCode.UnprocessableEntity, "{\"errors\":[\"Reference: must be unique - that value has been taken.\"]}");
            var customer = new FakeCustomer(NextId(), reference, (string)c["email"]!);
            _customers.Add(customer);
            return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = customer.ToJson() }.ToJsonString());
        }

        // GET /customers/{id}/subscriptions.json
        if (method == HttpMethod.Get && segments is ["customers", var ownerId, "subscriptions.json"])
        {
            var id = int.Parse(ownerId);
            var items = new JsonArray(_subscriptions.Where(s => s.CustomerId == id)
                .Select(s => (JsonNode)new JsonObject { ["subscription"] = ToJson(s) }).ToArray());
            return Json(HttpStatusCode.OK, items.ToJsonString());
        }

        // POST /subscriptions.json
        if (method == HttpMethod.Post && path == "/subscriptions.json")
        {
            var s = JsonNode.Parse(body!)!["subscription"]!;
            var handle = (string?)s["product_handle"];
            var customerId = (int?)s["customer_id"];
            var product = _products.FirstOrDefault(p => p.Handle == handle);
            if (product is null || customerId is null || _customers.All(c => c.Id != customerId))
                return Json(HttpStatusCode.UnprocessableEntity, "{\"errors\":[\"Product or customer is invalid.\"]}");
            var reference = (string?)s["reference"];
            if (reference is not null && _subscriptions.Any(x => x.Reference == reference))
                return Json(HttpStatusCode.UnprocessableEntity, "{\"errors\":[\"Reference has already been taken\"]}");
            var subscription = new FakeSubscription(NextId(), customerId.Value, handle!, reference)
            {
                PaymentCollectionMethod = (string?)s["payment_collection_method"],
            };
            _subscriptions.Add(subscription);
            return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = ToJson(subscription) }.ToJsonString());
        }

        // GET /subscriptions/lookup.json?reference=
        if (method == HttpMethod.Get && path == "/subscriptions/lookup.json")
        {
            var subscription = _subscriptions.FirstOrDefault(s => s.Reference == q.GetValueOrDefault("reference"));
            return subscription is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = ToJson(subscription) }.ToJsonString());
        }

        // GET | PUT | DELETE /subscriptions/{id}.json
        if (segments is ["subscriptions", var file] && file.EndsWith(".json", StringComparison.Ordinal)
            && int.TryParse(file[..^5], out var subscriptionId))
        {
            var subscription = _subscriptions.FirstOrDefault(s => s.Id == subscriptionId);
            if (subscription is null) return Json(HttpStatusCode.NotFound, "{\"errors\":[\"Not Found\"]}");

            if (method == HttpMethod.Put)
            {
                var s = JsonNode.Parse(body!)!["subscription"]!;
                var handle = (string?)s["product_handle"];
                if (handle is not null)
                {
                    if (_products.All(p => p.Handle != handle))
                        return Json(HttpStatusCode.UnprocessableEntity, "{\"errors\":[\"Product not found\"]}");
                    if ((bool?)s["product_change_delayed"] == true) subscription.NextProductHandle = handle;
                    else subscription.ProductHandle = handle;
                }
            }
            else if (method == HttpMethod.Delete)
            {
                if (subscription.State == "canceled")
                    return Json(HttpStatusCode.UnprocessableEntity, "{\"errors\":[\"The subscription is already canceled\"]}");
                subscription.State = "canceled";
                subscription.CanceledAt = DateTimeOffset.UtcNow;
            }
            return Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = ToJson(subscription) }.ToJsonString());
        }

        return Json(HttpStatusCode.NotFound, "{\"errors\":[\"No fake route for " + method + " " + path + "\"]}");
    }

    private JsonObject ToJson(FakeSubscription s)
    {
        var product = _products.First(p => p.Handle == s.ProductHandle);
        var customer = _customers.First(c => c.Id == s.CustomerId);
        return new JsonObject
        {
            ["id"] = s.Id,
            ["state"] = s.State,
            ["reference"] = s.Reference,
            ["product_price_in_cents"] = product.PriceInCents,
            ["currency"] = "USD",
            ["created_at"] = s.CreatedAt.ToString("O"),
            ["current_period_ends_at"] = s.CreatedAt.AddMonths(1).ToString("O"),
            ["next_assessment_at"] = s.CreatedAt.AddMonths(1).ToString("O"),
            ["canceled_at"] = s.CanceledAt?.ToString("O"),
            ["next_product_handle"] = s.NextProductHandle,
            ["payment_collection_method"] = s.PaymentCollectionMethod,
            ["product"] = product.ToJson(),
            ["customer"] = customer.ToJson(),
        };
    }

    private int NextId() => Interlocked.Increment(ref _nextId);

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static Dictionary<string, string> ParseQuery(string query) =>
        query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .ToDictionary(p => Uri.UnescapeDataString(p[0]), p => p.Length > 1 ? Uri.UnescapeDataString(p[1]) : string.Empty);

    public sealed record FakeProduct(int Id, string Handle, string Name, long PriceInCents, bool RequireCreditCard, bool Archived)
    {
        public JsonObject ToJson() => new()
        {
            ["id"] = Id,
            ["handle"] = Handle,
            ["name"] = Name,
            ["price_in_cents"] = PriceInCents,
            ["interval"] = 1,
            ["interval_unit"] = "month",
            ["require_credit_card"] = RequireCreditCard,
            ["archived_at"] = Archived ? "2024-01-01T00:00:00Z" : null,
        };
    }

    public sealed record FakeCustomer(int Id, string? Reference, string Email)
    {
        public JsonObject ToJson() => new() { ["id"] = Id, ["reference"] = Reference, ["email"] = Email, ["first_name"] = "F", ["last_name"] = "L" };
    }

    public sealed class FakeSubscription
    {
        public FakeSubscription(int id, int customerId, string productHandle, string? reference)
        {
            Id = id;
            CustomerId = customerId;
            ProductHandle = productHandle;
            Reference = reference;
        }

        public int Id { get; }
        public int CustomerId { get; }
        public string ProductHandle { get; set; }
        public string? Reference { get; }
        public string State { get; set; } = "active";
        public string? NextProductHandle { get; set; }
        public string? PaymentCollectionMethod { get; set; }
        public DateTimeOffset CreatedAt { get; } = DateTimeOffset.UtcNow;
        public DateTimeOffset? CanceledAt { get; set; }
    }
}
