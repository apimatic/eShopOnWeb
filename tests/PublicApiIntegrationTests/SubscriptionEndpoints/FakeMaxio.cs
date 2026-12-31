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
/// In-memory stand-in for the operations of the Maxio API that the application uses. Like the real one, it enforces
/// that references are unique.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    private readonly object _lock = new();
    private long _nextId = 1;

    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();
    public bool IsDown { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadFromJsonAsync<JsonObject>(cancellationToken);
        await Task.Delay(20, cancellationToken);
        lock (_lock)
        {
            return Handle(request, body);
        }
    }

    private HttpResponseMessage Handle(HttpRequestMessage request, JsonObject? body)
    {
        if (IsDown)
        {
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        }

        var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
        switch ($"{request.Method} {request.RequestUri.AbsolutePath}")
        {
            case "GET /site.json":
                return Json(HttpStatusCode.OK, Wrap("site", new JsonObject { ["currency"] = "USD" }));
            case "GET /product_families/handle:test-family/products.json":
                return Json(HttpStatusCode.OK, new JsonArray(Wrap("product", Product("gold", 4950, false)), Wrap("product", Product("card", 100, true))));
            case "GET /customers/lookup.json":
                return Lookup("customer", Customers, query["reference"]);
            case "POST /customers.json":
                return Create("customer", Customers, body!["customer"]!.AsObject());
            case "GET /subscriptions/lookup.json":
                return Lookup("subscription", Subscriptions, query["reference"]);
            case "GET /subscriptions.json":
                return Json(HttpStatusCode.OK, new JsonArray(Subscriptions
                    .Where(s => s["customer_id"]!.ToString() == query["customer_id"])
                    .Select(s => (JsonNode)Wrap("subscription", s)).ToArray()));
            case "POST /subscriptions.json":
                var subscription = body!["subscription"]!.AsObject();
                subscription["state"] = "active";
                subscription["currency"] = "USD";
                subscription["product_price_in_cents"] = 4950;
                subscription["next_assessment_at"] = "2027-02-01T00:00:00+00:00";
                subscription["created_at"] = DateTimeOffset.UtcNow.ToString("O");
                subscription["product"] = Product(subscription["product_handle"]!.ToString(), 4950, false);
                return Create("subscription", Subscriptions, subscription);
            default:
                return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private HttpResponseMessage Create(string type, List<JsonObject> store, JsonObject item)
    {
        if (store.Any(existing => existing["reference"]!.ToString() == item["reference"]!.ToString()))
        {
            return Json(HttpStatusCode.UnprocessableEntity,
                new JsonObject { ["errors"] = new JsonArray("Reference: must be unique - that value has been taken.") });
        }

        item["id"] = _nextId++;
        store.Add(item);
        return Json(HttpStatusCode.Created, Wrap(type, item));
    }

    private static HttpResponseMessage Lookup(string type, List<JsonObject> store, string? reference)
    {
        var item = store.SingleOrDefault(existing => existing["reference"]!.ToString() == reference);
        return item is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Json(HttpStatusCode.OK, Wrap(type, item));
    }

    private static JsonObject Product(string handle, int price, bool requireCard) => new()
    {
        ["name"] = $"{handle} plan",
        ["handle"] = handle,
        ["price_in_cents"] = price,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["require_credit_card"] = requireCard
    };

    private static JsonObject Wrap(string type, JsonObject item) => new() { [type] = item.DeepClone() };

    private static HttpResponseMessage Json(HttpStatusCode statusCode, JsonNode body) => new(statusCode) { Content = JsonContent.Create(body) };
}
