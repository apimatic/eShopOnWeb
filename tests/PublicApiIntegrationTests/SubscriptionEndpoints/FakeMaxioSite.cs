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
/// Stands in for the Maxio API, including its rule that customer and subscription references are unique.
/// </summary>
internal class FakeMaxioSite : HttpMessageHandler
{
    private readonly object _lock = new();

    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();
    public bool IsDown { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        await Task.Delay(20, cancellationToken); // Gives concurrent requests the chance to interleave

        lock (_lock)
        {
            var (status, response) = IsDown ? (HttpStatusCode.BadGateway, null) : Handle(request, body);
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(response?.ToJsonString() ?? "", Encoding.UTF8, "application/json")
            };
        }
    }

    private (HttpStatusCode, JsonNode?) Handle(HttpRequestMessage request, JsonNode? body)
    {
        var reference = HttpUtility.ParseQueryString(request.RequestUri!.Query)["reference"];
        switch ($"{request.Method} {request.RequestUri.AbsolutePath}")
        {
            case "GET /site.json":
                return (HttpStatusCode.OK, JsonNode.Parse("""{"site":{"currency":"USD","relationship_invoicing_enabled":true}}"""));
            case "GET /product_families/handle:test-family/products.json":
                return (HttpStatusCode.OK, new JsonArray(Product(1, "gold", 1999), Product(2, "silver", 999)));
            case "GET /customers/lookup.json":
                return Lookup(Customers, "customer", reference);
            case "GET /subscriptions/lookup.json":
                return Lookup(Subscriptions, "subscription", reference);
            case "POST /customers.json":
                return Create(Customers, "customer", body!, _ => { });
            case "POST /subscriptions.json":
                return Create(Subscriptions, "subscription", body!, subscription =>
                {
                    var product = (string?)subscription["product_handle"] == "gold" ? Product(1, "gold", 1999) : Product(2, "silver", 999);
                    subscription["product"] = product["product"]!.DeepClone();
                    subscription["product_price_in_cents"] = (long)product["product"]!["price_in_cents"]!;
                    subscription["state"] = "active";
                    subscription["currency"] = "USD";
                    subscription["next_assessment_at"] = "2030-01-31T00:00:00Z";
                });
            default:
                var customerId = long.Parse(request.RequestUri.Segments[2].TrimEnd('/'));
                return (HttpStatusCode.OK, new JsonArray(Subscriptions.Where(s => (long)s["customer_id"]! == customerId)
                    .Select(s => (JsonNode)new JsonObject { ["subscription"] = s.DeepClone() }).ToArray()));
        }
    }

    private static JsonObject Product(int id, string handle, long price) => new()
    {
        ["product"] = new JsonObject
        {
            ["id"] = id, ["handle"] = handle, ["name"] = handle, ["price_in_cents"] = price, ["interval"] = 1, ["interval_unit"] = "month"
        }
    };

    private static (HttpStatusCode, JsonNode?) Lookup(List<JsonObject> items, string root, string? reference)
    {
        var item = items.SingleOrDefault(i => (string?)i["reference"] == reference);
        return item is null ? (HttpStatusCode.NotFound, null) : (HttpStatusCode.OK, new JsonObject { [root] = item.DeepClone() });
    }

    private static (HttpStatusCode, JsonNode?) Create(List<JsonObject> items, string root, JsonNode body, Action<JsonObject> complete)
    {
        var item = body[root]!.DeepClone().AsObject();
        if (items.Any(i => (string?)i["reference"] == (string?)item["reference"]))
        {
            return (HttpStatusCode.UnprocessableEntity,
                JsonNode.Parse("""{"errors":["Reference: must be unique - that value has been taken."]}"""));
        }

        item["id"] = 1000 + items.Count;
        complete(item);
        items.Add(item);
        return (HttpStatusCode.Created, new JsonObject { [root] = item.DeepClone() });
    }
}
