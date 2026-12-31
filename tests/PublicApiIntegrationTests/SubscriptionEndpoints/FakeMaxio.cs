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

/// <summary>
/// Stands in for Maxio below the SDK's HttpClient. It keeps customers and subscriptions, and does not refuse a
/// repeated subscription reference, so that only the application prevents duplicates.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    public enum Fault
    {
        /// <summary>The connection breaks before Maxio acts.</summary>
        LostRequest,

        /// <summary>Maxio acts, and the connection breaks before its answer arrives.</summary>
        LostResponse
    }

    public record SentRequest(HttpMethod Method, Uri Uri, string? Authorization, JsonNode? Body);

    private readonly object _lock = new();
    private readonly List<SentRequest> _requests = new();
    private readonly List<JsonObject> _customers = new();
    private readonly List<JsonObject> _subscriptions = new();
    private readonly List<(string Method, string Path, Fault? Fault, HttpStatusCode Status, string Body)> _faults = new();
    private int _nextId = 1000;

    public List<JsonObject> Products { get; } = new()
    {
        Product("pro", "Pro Plan", 29900),
        Product("basic", "Basic Plan", 2900),
        Product("card-only", "Card Plan", 500, requireCreditCard: true),
        Product("retired", "Retired Plan", 100, archivedAt: "2024-01-01T00:00:00Z")
    };

    public bool RelationshipInvoicing { get; set; } = true;
    public TimeSpan WriteDelay { get; set; } = TimeSpan.Zero;

    public IReadOnlyList<SentRequest> Requests { get { lock (_lock) { return _requests.ToList(); } } }
    public IReadOnlyList<JsonObject> Customers { get { lock (_lock) { return _customers.ToList(); } } }
    public IReadOnlyList<JsonObject> Subscriptions { get { lock (_lock) { return _subscriptions.ToList(); } } }
    public int Count(HttpMethod method, string path) => Requests.Count(r => r.Method == method && r.Uri.AbsolutePath.EndsWith(path));

    /// <summary>Applies to every matching request until <see cref="Recover"/>.</summary>
    public void Break(HttpMethod method, string path, Fault fault) => _faults.Add((method.Method, path, fault, default, ""));
    public void Answer(HttpMethod method, string path, HttpStatusCode status, string body = "") => _faults.Add((method.Method, path, null, status, body));
    public void Recover() => _faults.Clear();

    public static JsonObject Product(string handle, string name, long cents, bool requireCreditCard = false, string? archivedAt = null) => new()
    {
        ["id"] = 1,
        ["handle"] = handle,
        ["name"] = name,
        ["price_in_cents"] = cents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["require_credit_card"] = requireCreditCard,
        ["archived_at"] = archivedAt
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        lock (_lock)
        {
            _requests.Add(new SentRequest(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), body));
        }
        if (request.Method == HttpMethod.Post)
        {
            await Task.Delay(WriteDelay, cancellationToken);
        }

        var path = request.RequestUri!.AbsolutePath;
        foreach (var fault in _faults.Where(f => f.Method == request.Method.Method && path.EndsWith(f.Path)).Take(1))
        {
            if (fault.Fault is null)
            {
                return Respond(fault.Status, fault.Body);
            }
            if (fault.Fault == Fault.LostResponse)
            {
                Handle(request, body);
            }
            throw new HttpRequestException("connection reset");
        }
        return Handle(request, body);
    }

    private HttpResponseMessage Handle(HttpRequestMessage request, JsonNode? body)
    {
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        var reference = Uri.UnescapeDataString(request.RequestUri.Query.TrimStart('?').Split('&')
            .FirstOrDefault(p => p.StartsWith("reference="))?["reference=".Length..] ?? "");

        lock (_lock)
        {
            switch (request.Method.Method)
            {
                case "GET" when path.EndsWith("/product_families/handle:test-family/products.json"):
                    var page = request.RequestUri.Query.Contains("page=1&") || request.RequestUri.Query.EndsWith("page=1") ? Products : new List<JsonObject>();
                    return Respond(HttpStatusCode.OK, new JsonArray(page.Select(p => (JsonNode)Wrap("product", p)).ToArray()));

                case "GET" when path.EndsWith("/site.json"):
                    return Respond(HttpStatusCode.OK, new JsonObject
                    {
                        ["site"] = new JsonObject { ["currency"] = "USD", ["relationship_invoicing_enabled"] = RelationshipInvoicing }
                    });

                case "GET" when path.EndsWith("/customers/lookup.json"):
                    var customer = _customers.FirstOrDefault(c => (string?)c["reference"] == reference);
                    return customer is null ? Respond(HttpStatusCode.NotFound, "") : Respond(HttpStatusCode.OK, Wrap("customer", customer));

                case "POST" when path.EndsWith("/customers.json"):
                    var newCustomer = (JsonObject)body!["customer"]!.DeepClone();
                    if (_customers.Any(c => (string?)c["reference"] == (string?)newCustomer["reference"]))
                    {
                        return Respond(HttpStatusCode.UnprocessableEntity, """{"errors":["Reference: must be unique - that value has been taken."]}""");
                    }
                    newCustomer["id"] = _nextId++;
                    _customers.Add(newCustomer);
                    return Respond(HttpStatusCode.Created, Wrap("customer", newCustomer));

                case "GET" when path.EndsWith("/subscriptions.json") && path.Contains("/customers/"):
                    var customerId = int.Parse(path.Split('/')[^2]);
                    return Respond(HttpStatusCode.OK, new JsonArray(_subscriptions
                        .Where(s => (int)s["customer"]!["id"]! == customerId)
                        .Select(s => (JsonNode)Wrap("subscription", s)).ToArray()));

                case "GET" when path.EndsWith("/subscriptions/lookup.json"):
                    var found = _subscriptions.FirstOrDefault(s => (string?)s["reference"] == reference);
                    return found is null ? Respond(HttpStatusCode.NotFound, "") : Respond(HttpStatusCode.OK, Wrap("subscription", found));

                case "POST" when path.EndsWith("/subscriptions.json"):
                    var sent = body!["subscription"]!;
                    var owner = _customers.Single(c => (int)c["id"]! == (int)sent["customer_id"]!);
                    var product = Products.Single(p => (string?)p["handle"] == (string?)sent["product_handle"]);
                    var subscription = new JsonObject
                    {
                        ["id"] = _nextId++,
                        ["state"] = "active",
                        ["reference"] = (string?)sent["reference"],
                        ["product_price_in_cents"] = (long)product["price_in_cents"]!,
                        ["next_assessment_at"] = "2030-02-01T00:00:00Z",
                        ["created_at"] = "2030-01-01T00:00:00Z",
                        ["product"] = product.DeepClone(),
                        ["customer"] = owner.DeepClone()
                    };
                    _subscriptions.Add(subscription);
                    return Respond(HttpStatusCode.Created, Wrap("subscription", subscription));

                default:
                    return Respond(HttpStatusCode.NotFound, "");
            }
        }
    }

    private static JsonObject Wrap(string name, JsonObject value) => new() { [name] = value.DeepClone() };
    private static HttpResponseMessage Respond(HttpStatusCode status, JsonNode body) => Respond(status, body.ToJsonString());
    private static HttpResponseMessage Respond(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };
}
