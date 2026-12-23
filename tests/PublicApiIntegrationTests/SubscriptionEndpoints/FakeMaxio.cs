using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// In-memory stand-in for the parts of a Maxio site used by the application, mirroring behavior observed on a sandbox:
/// customer and subscription references are unique, and a violation is a 422.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    private readonly object _lock = new();
    private long _nextId = 1000;

    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();
    public bool IsDown { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));

        // Leave a window for concurrent requests to interleave.
        await Task.Delay(20, cancellationToken);

        lock (_lock)
        {
            return IsDown ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Handle(request, body);
        }
    }

    private HttpResponseMessage Handle(HttpRequestMessage request, JsonNode? body)
    {
        var path = request.RequestUri!.AbsolutePath;
        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);

        switch (request.Method.Method, path)
        {
            case ("GET", "/site.json"):
                return Json(new { site = new { currency = "USD", relationship_invoicing_enabled = true } });
            case ("GET", "/product_families/handle:test-family/products.json"):
                return Json(new[] { "gold", "card-only" }.Select(h => new { product = Product(h) }));
            case ("GET", "/products/handle/gold.json"):
                return Json(new { product = Product("gold") });
            case ("GET", "/products/handle/card-only.json"):
                return Json(new { product = Product("card-only") });
            case ("GET", "/customers/lookup.json"):
                var customer = Customers.SingleOrDefault(c => (string?)c["reference"] == query["reference"]);
                return customer is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Json(new { customer });
            case ("POST", "/customers.json"):
                return Create(Customers, "customer", body!["customer"]!);
            case ("POST", "/subscriptions.json"):
                var subscription = body!["subscription"]!;
                subscription["state"] = "active";
                subscription["currency"] = "USD";
                subscription["product_price_in_cents"] = 1050;
                subscription["created_at"] = "2026-12-01T00:00:00Z";
                subscription["next_assessment_at"] = "2027-01-01T00:00:00Z";
                subscription["product"] = Product((string)subscription["product_handle"]!);
                return Create(Subscriptions, "subscription", subscription);
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json"))
        {
            var customerId = path.Split('/')[2];
            return Json(Subscriptions.Where(s => s["customer_id"]!.ToString() == customerId).Select(subscription => new { subscription }));
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private HttpResponseMessage Create(List<JsonObject> store, string name, JsonNode resource)
    {
        if (store.Any(r => (string?)r["reference"] == (string?)resource["reference"]))
        {
            return Json(new { errors = new[] { "Reference: must be unique - that value has been taken." } }, HttpStatusCode.UnprocessableEntity);
        }

        var created = resource.DeepClone().AsObject();
        created["id"] = _nextId++;
        store.Add(created);
        return Json(new Dictionary<string, object> { [name] = created }, HttpStatusCode.Created);
    }

    private static JsonObject Product(string handle) => new()
    {
        ["handle"] = handle,
        ["name"] = $"{handle} plan",
        ["price_in_cents"] = 1050,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["require_credit_card"] = handle == "card-only",
        ["product_family"] = new JsonObject { ["handle"] = "test-family" }
    };

    private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = JsonContent.Create(value) };
}
