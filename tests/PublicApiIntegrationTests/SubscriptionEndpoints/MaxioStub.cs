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
/// A stand-in for the Maxio Advanced Billing HTTP API, plugged in underneath the real SDK client as its
/// primary <see cref="HttpMessageHandler"/> — so the tests exercise the real request/response mapping and no
/// test can ever reach a real Maxio site. It keeps customers and subscriptions in memory, records every
/// request it receives, and lets a test intercept a request to inject a provider or transport fault.
/// </summary>
public sealed class MaxioStub : HttpMessageHandler
{
    public sealed record Received(HttpMethod Method, Uri Uri, string? Body, string? Authorization)
    {
        public string Path => Uri.AbsolutePath;
        public JsonNode? Json => Body is null ? null : JsonNode.Parse(Body);
    }

    public sealed record StubProduct(string Handle, string Name, long PriceInCents, bool RequireCreditCard = false, bool Archived = false);

    private readonly object _gate = new();
    private readonly List<Received> _requests = new();
    private readonly Dictionary<string, JsonObject> _customersByReference = new();
    private readonly Dictionary<string, JsonObject> _subscriptionsByReference = new();
    private int _nextId = 5000;

    public List<StubProduct> Products { get; } = new()
    {
        new StubProduct("plan-a", "Plan A", 2900),
        new StubProduct("plan-b", "Plan B", 29900),
        new StubProduct("plan-card", "Card Plan", 1250, RequireCreditCard: true),
        new StubProduct("plan-retired", "Retired Plan", 100, Archived: true),
    };

    /// <summary>
    /// Called for every request before the stub answers. Return a response to answer in its place, throw to
    /// simulate a transport failure, or return null to let the stub answer normally.
    /// </summary>
    public Func<Received, HttpResponseMessage?>? Intercept { get; set; }

    /// <summary>Artificial latency of the two POSTs — widens the window concurrent requests race in.</summary>
    public TimeSpan WriteDelay { get; set; } = TimeSpan.Zero;

    public IReadOnlyList<Received> Requests
    {
        get { lock (_gate) return _requests.ToList(); }
    }

    public IReadOnlyList<Received> RequestsTo(HttpMethod method, string pathSuffix) =>
        Requests.Where(r => r.Method == method && r.Path.EndsWith(pathSuffix, StringComparison.Ordinal)).ToList();

    public int SubscriptionCount
    {
        get { lock (_gate) return _subscriptionsByReference.Count; }
    }

    public int CustomerCount
    {
        get { lock (_gate) return _customersByReference.Count; }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // Read the body now: the SDK disposes request content once the attempt is over.
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var received = new Received(request.Method, request.RequestUri!, body, request.Headers.Authorization?.ToString());
        lock (_gate) _requests.Add(received);

        var response = Intercept?.Invoke(received);
        if (response is null)
        {
            if (request.Method == HttpMethod.Post && WriteDelay > TimeSpan.Zero)
            {
                await Task.Delay(WriteDelay, cancellationToken);
            }

            response = Answer(received);
        }

        response.RequestMessage = request;
        return response;
    }

    /// <summary>The stub's normal behaviour for a request; public so an interceptor can let a write "land" and then fail.</summary>
    public HttpResponseMessage Answer(Received request)
    {
        lock (_gate)
        {
            var path = request.Path;
            if (request.Method == HttpMethod.Get && path.Contains("/product_families/") && path.EndsWith("/products.json"))
            {
                return Json(HttpStatusCode.OK, new JsonArray(Products.Select(p => (JsonNode)new JsonObject { ["product"] = ProductJson(p) }).ToArray()));
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json"))
            {
                return _customersByReference.TryGetValue(Query(request.Uri, "reference"), out var customer)
                    ? Json(HttpStatusCode.OK, new JsonObject { ["customer"] = customer.DeepClone() })
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                var input = request.Json!["customer"]!;
                var reference = (string?)input["reference"] ?? string.Empty;
                if (_customersByReference.ContainsKey(reference))
                {
                    return Errors("Reference: must be unique - that value has been taken.");
                }

                var customer = new JsonObject
                {
                    ["id"] = _nextId++,
                    ["first_name"] = (string?)input["first_name"],
                    ["last_name"] = (string?)input["last_name"],
                    ["email"] = (string?)input["email"],
                    ["reference"] = reference,
                };
                _customersByReference[reference] = customer;
                return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = customer.DeepClone() });
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions/lookup.json"))
            {
                return _subscriptionsByReference.TryGetValue(Query(request.Uri, "reference"), out var subscription)
                    ? Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = subscription.DeepClone() })
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                var input = request.Json!["subscription"]!;
                var product = Products.FirstOrDefault(p => p.Handle == (string?)input["product_handle"] && !p.Archived);
                if (product is null)
                {
                    return Errors("Product: could not be found.");
                }

                if (!_customersByReference.TryGetValue((string?)input["customer_reference"] ?? string.Empty, out var customer))
                {
                    return Errors("Customer: could not be found.");
                }

                var collectionMethod = (string?)input["payment_collection_method"] ?? "automatic";
                if (collectionMethod == "automatic")
                {
                    // What the real site answers when nothing is on file to charge.
                    return Errors(product.RequireCreditCard
                        ? "Payment profile: cannot be blank."
                        : "No payment method was on file for the balance");
                }

                var subscription = SubscriptionJson(product, customer, (string?)input["reference"], collectionMethod);
                _subscriptionsByReference[(string?)input["reference"] ?? Guid.NewGuid().ToString()] = subscription;
                return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = subscription.DeepClone() });
            }

            if (request.Method == HttpMethod.Get && path.Contains("/customers/") && path.EndsWith("/subscriptions.json"))
            {
                var customerId = int.Parse(path.Split('/')[^2]);
                if (_customersByReference.Values.All(c => (int)c["id"]! != customerId))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                var items = _subscriptionsByReference.Values
                    .Where(s => (int)s["customer"]!["id"]! == customerId)
                    .Select(s => (JsonNode)new JsonObject { ["subscription"] = s.DeepClone() })
                    .ToArray();
                return Json(HttpStatusCode.OK, new JsonArray(items));
            }

            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        }
    }

    public static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) => Raw(status, body.ToJsonString());

    public static HttpResponseMessage Raw(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Errors(params string[] errors) =>
        Raw(HttpStatusCode.UnprocessableEntity, JsonSerializer.Serialize(new { errors }));

    private static JsonObject ProductJson(StubProduct product) => new()
    {
        ["id"] = 9000 + Math.Abs(product.Handle.GetHashCode() % 1000),
        ["name"] = product.Name,
        ["handle"] = product.Handle,
        ["description"] = null,
        ["price_in_cents"] = product.PriceInCents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["require_credit_card"] = product.RequireCreditCard,
        ["archived_at"] = product.Archived ? "2025-06-01T00:00:00-04:00" : null,
        ["product_family"] = new JsonObject { ["id"] = 1, ["handle"] = "test-family", ["name"] = "Test family" },
    };

    private JsonObject SubscriptionJson(StubProduct product, JsonObject customer, string? reference, string collectionMethod) => new()
    {
        ["id"] = _nextId++,
        ["state"] = "active",
        ["reference"] = reference,
        ["currency"] = "USD",
        ["product_price_in_cents"] = product.PriceInCents,
        ["payment_collection_method"] = collectionMethod,
        ["created_at"] = "2026-01-15T10:00:00-05:00",
        ["activated_at"] = "2026-01-15T10:00:01-05:00",
        ["current_period_ends_at"] = "2026-02-15T10:00:00-05:00",
        ["next_assessment_at"] = "2026-02-15T10:00:00-05:00",
        ["customer"] = customer.DeepClone(),
        ["product"] = ProductJson(product),
    };

    private static string Query(Uri uri, string key) =>
        uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .Where(pair => pair[0] == key)
            .Select(pair => Uri.UnescapeDataString(pair.Length > 1 ? pair[1] : string.Empty))
            .FirstOrDefault() ?? string.Empty;
}
