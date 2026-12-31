using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// An in-memory stand-in for the Maxio API that, like the real one, enforces unique references.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    private readonly object _lock = new();

    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();
    public bool IsDown { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await Task.Delay(20, cancellationToken);
        if (IsDown) return Json(HttpStatusCode.ServiceUnavailable, new JsonObject());

        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        var path = request.RequestUri!.AbsolutePath;
        lock (_lock)
        {
            switch (request.Method.Method, path)
            {
                case ("GET", "/site.json"):
                    return Json(HttpStatusCode.OK, new JsonObject { ["site"] = new JsonObject { ["currency"] = "USD" } });
                case ("GET", "/product_families/handle:test-family/products.json"):
                    return Json(HttpStatusCode.OK, new JsonArray(
                        Wrap("product", Product("pro", 29900, false)), Wrap("product", Product("basic", 2900, false)), Wrap("product", Product("card-only", 1000, true))));
                case ("GET", "/customers/lookup.json"):
                    var reference = HttpUtility.ParseQueryString(request.RequestUri.Query)["reference"];
                    var customer = Customers.SingleOrDefault(c => (string?)c["reference"] == reference);
                    return customer is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Json(HttpStatusCode.OK, Wrap("customer", customer));
                case ("POST", "/customers.json"):
                    return Create("customer", Customers, body!["customer"]!.AsObject());
                case ("POST", "/subscriptions.json"):
                    var subscription = body!["subscription"]!.AsObject();
                    var handle = (string)subscription["product_handle"]!;
                    subscription["state"] = "active";
                    subscription["currency"] = "USD";
                    subscription["product_price_in_cents"] = handle == "pro" ? 29900 : 2900;
                    subscription["next_assessment_at"] = "2027-01-31T13:57:33+05:00";
                    subscription["created_at"] = DateTimeOffset.UtcNow.ToString("O");
                    subscription["product"] = Product(handle, 29900, false);
                    return Create("subscription", Subscriptions, subscription);
                case ("GET", _) when path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json"):
                    var customerId = long.Parse(path.Split('/')[2]);
                    return Json(HttpStatusCode.OK, new JsonArray(Subscriptions.Where(s => (long)s["customer_id"]! == customerId).Select(s => (JsonNode)Wrap("subscription", s)).ToArray()));
                default:
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }
    }

    private static HttpResponseMessage Create(string kind, List<JsonObject> items, JsonObject item)
    {
        if (items.Any(i => (string?)i["reference"] == (string?)item["reference"]))
        {
            return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Reference: must be unique - that value has been taken.") });
        }

        item = item.DeepClone().AsObject();
        item["id"] = (long)(items.Count + 1);
        items.Add(item);
        return Json(HttpStatusCode.Created, Wrap(kind, item));
    }

    private static JsonObject Product(string handle, int cents, bool requireCard) => new()
    {
        ["handle"] = handle, ["name"] = handle, ["price_in_cents"] = cents, ["interval"] = 1, ["interval_unit"] = "month", ["require_credit_card"] = requireCard
    };

    private static JsonObject Wrap(string name, JsonObject value) => new() { [name] = value.DeepClone() };

    private static HttpResponseMessage Json(HttpStatusCode statusCode, JsonNode body)
        => new(statusCode) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
}
