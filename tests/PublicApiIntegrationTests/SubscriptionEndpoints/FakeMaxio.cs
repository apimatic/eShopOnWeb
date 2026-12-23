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

public sealed record MaxioCall(HttpMethod Method, string Host, string Path, string Query, string? Body, string? Authorization);

/// <summary>
/// An in-memory stand-in for the Maxio Advanced Billing API, plugged in as the primary handler of the
/// SDK's HttpClient so the real SDK and the real gateway run against it and nothing reaches the network.
/// It speaks only the six routes the integration uses.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    public const string FamilyHandle = "test-family";

    private readonly object _gate = new();
    private readonly List<MaxioCall> _calls = new();
    private readonly List<JsonObject> _products = new();
    private readonly List<JsonObject> _customers = new();
    private readonly List<JsonObject> _subscriptions = new();
    private int _nextId = 1000;

    /// <summary>Runs before the fake answers. Return a response to answer instead, or throw to fail the connection.</summary>
    public Func<MaxioCall, HttpResponseMessage?>? Before { get; set; }

    /// <summary>Runs after the fake has applied the call. Throw to lose the answer of a write that did land.</summary>
    public Action<MaxioCall>? After { get; set; }

    /// <summary>Slows every create down, so two requests genuinely overlap.</summary>
    public TimeSpan WriteDelay { get; set; } = TimeSpan.Zero;

    public FakeMaxio()
    {
        AddProduct("basic-plan", "Basic Plan", 2900);
        AddProduct("eshop-pro", "Pro Plan", 29900);
    }

    public IReadOnlyList<MaxioCall> Calls
    {
        get { lock (_gate) { return _calls.ToList(); } }
    }

    public int Count(HttpMethod method, string path) => Calls.Count(c => c.Method == method && c.Path == path);

    public int CustomerCount { get { lock (_gate) { return _customers.Count; } } }

    public int SubscriptionCount { get { lock (_gate) { return _subscriptions.Count; } } }

    public void AddProduct(string handle, string name, long priceInCents, bool requireCreditCard = false, bool archived = false)
    {
        lock (_gate)
        {
            _products.Add(new JsonObject
            {
                ["id"] = _nextId++,
                ["name"] = name,
                ["handle"] = handle,
                ["description"] = name + " description",
                ["price_in_cents"] = priceInCents,
                ["interval"] = 1,
                ["interval_unit"] = "month",
                ["require_credit_card"] = requireCreditCard,
                ["archived_at"] = archived ? "2026-01-01T00:00:00Z" : null,
                ["product_family"] = new JsonObject { ["handle"] = FamilyHandle }
            });
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // The SDK disposes request content after each attempt, so the body is read here or never.
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var call = new MaxioCall(request.Method, request.RequestUri!.Host, request.RequestUri.AbsolutePath, request.RequestUri.Query, body,
            request.Headers.Authorization?.ToString());
        lock (_gate) { _calls.Add(call); }

        var intercepted = Before?.Invoke(call);
        if (intercepted is not null)
        {
            intercepted.RequestMessage = request;
            return intercepted;
        }

        if (request.Method == HttpMethod.Post && WriteDelay > TimeSpan.Zero)
        {
            await Task.Delay(WriteDelay, cancellationToken);
        }

        HttpResponseMessage response;
        lock (_gate) { response = Handle(call); }
        response.RequestMessage = request;

        After?.Invoke(call);
        return response;
    }

    private HttpResponseMessage Handle(MaxioCall call)
    {
        var path = Uri.UnescapeDataString(call.Path);
        var query = System.Web.HttpUtility.ParseQueryString(call.Query);

        if (call.Method == HttpMethod.Get && path.StartsWith("/product_families/") && path.EndsWith("/products.json"))
        {
            var family = path["/product_families/".Length..^"/products.json".Length];
            if (family != "handle:" + FamilyHandle)
            {
                return Json(HttpStatusCode.NotFound, JsonValue.Create("Product family not found"));
            }

            var page = int.Parse(query["page"] ?? "1");
            var perPage = int.Parse(query["per_page"] ?? "20");
            var items = _products.Skip((page - 1) * perPage).Take(perPage)
                .Select(p => (JsonNode)new JsonObject { ["product"] = p.DeepClone() }).ToArray();
            return Json(HttpStatusCode.OK, new JsonArray(items));
        }

        if (call.Method == HttpMethod.Get && path == "/customers/lookup.json")
        {
            var customer = _customers.FirstOrDefault(c => (string?)c["reference"] == query["reference"]);
            return customer is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : Json(HttpStatusCode.OK, new JsonObject { ["customer"] = customer.DeepClone() });
        }

        if (call.Method == HttpMethod.Post && path == "/customers.json")
        {
            var input = JsonNode.Parse(call.Body!)!["customer"]!.AsObject();
            var reference = (string?)input["reference"];
            if (_customers.Any(c => (string?)c["reference"] == reference))
            {
                return Json(HttpStatusCode.UnprocessableEntity,
                    new JsonObject { ["errors"] = new JsonArray("Reference: must be unique - that value has been taken.") });
            }

            var customer = new JsonObject
            {
                ["id"] = _nextId++,
                ["first_name"] = (string?)input["first_name"],
                ["last_name"] = (string?)input["last_name"],
                ["email"] = (string?)input["email"],
                ["reference"] = reference
            };
            _customers.Add(customer);
            return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = customer.DeepClone() });
        }

        if (call.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
        {
            var subscription = _subscriptions.FirstOrDefault(s => (string?)s["reference"] == query["reference"]);
            return subscription is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = subscription.DeepClone() });
        }

        if (call.Method == HttpMethod.Post && path == "/subscriptions.json")
        {
            var input = JsonNode.Parse(call.Body!)!["subscription"]!.AsObject();
            var product = _products.FirstOrDefault(p => (string?)p["handle"] == (string?)input["product_handle"]);
            var customer = _customers.FirstOrDefault(c => (int?)c["id"] == (int?)input["customer_id"]);
            if (product is null || customer is null)
            {
                return Json(HttpStatusCode.UnprocessableEntity,
                    new JsonObject { ["errors"] = new JsonArray("Product or customer could not be found.") });
            }

            var subscription = new JsonObject
            {
                ["id"] = _nextId++,
                ["state"] = "active",
                ["reference"] = (string?)input["reference"],
                ["product_price_in_cents"] = (long?)product["price_in_cents"],
                ["currency"] = "USD",
                ["payment_collection_method"] = (string?)input["payment_collection_method"],
                ["created_at"] = "2026-12-23T10:00:00Z",
                ["activated_at"] = "2026-12-23T10:00:01Z",
                ["current_period_ends_at"] = "2027-01-23T10:00:00Z",
                ["next_assessment_at"] = "2027-01-23T10:00:00Z",
                ["customer"] = customer.DeepClone(),
                ["product"] = product.DeepClone()
            };
            _subscriptions.Add(subscription);
            return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = subscription.DeepClone() });
        }

        if (call.Method == HttpMethod.Get && path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json"))
        {
            var customerId = int.Parse(path["/customers/".Length..^"/subscriptions.json".Length]);
            var items = _subscriptions.Where(s => (int?)s["customer"]!["id"] == customerId)
                .Select(s => (JsonNode)new JsonObject { ["subscription"] = s.DeepClone() }).ToArray();
            return Json(HttpStatusCode.OK, new JsonArray(items));
        }

        return new HttpResponseMessage(HttpStatusCode.NotImplemented);
    }

    public static HttpResponseMessage Json(HttpStatusCode status, JsonNode? body) =>
        new(status)
        {
            Content = new StringContent(body is null ? "null" : body.ToJsonString(), Encoding.UTF8, "application/json")
        };
}
