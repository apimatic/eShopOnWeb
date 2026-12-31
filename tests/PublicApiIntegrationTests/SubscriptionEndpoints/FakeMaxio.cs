using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>An in-memory stand-in for the parts of the Maxio API the integration calls.</summary>
internal class FakeMaxio : HttpMessageHandler
{
    private long _nextId = 100;
    private readonly ConcurrentDictionary<string, long> _customers = new();
    private readonly ConcurrentDictionary<string, (long CustomerId, string Json)> _subscriptions = new();

    public int SubscriptionCount => _subscriptions.Count;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var query = request.RequestUri.Query;
        var reference = query.StartsWith("?reference=") ? Uri.UnescapeDataString(query["?reference=".Length..]) : "";
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));

        if (path == "/site.json") return Json("""{"site":{"currency":"USD"}}""");

        if (path.EndsWith("/products.json"))
        {
            return Json("""
                [{"product":{"handle":"pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false}}]
                """);
        }

        if (path == "/customers/lookup.json")
        {
            return _customers.TryGetValue(reference, out var id) ? Json(Customer(id, reference)) : Status(HttpStatusCode.NotFound);
        }

        if (path == "/customers.json")
        {
            var newReference = body!["customer"]!["reference"]!.GetValue<string>();
            var id = Interlocked.Increment(ref _nextId);
            return _customers.TryAdd(newReference, id) ? Json(Customer(id, newReference), HttpStatusCode.Created) : Taken();
        }

        if (path == "/subscriptions.json")
        {
            var attributes = body!["subscription"]!;
            var subscriptionReference = attributes["reference"]!.GetValue<string>();
            var customerId = attributes["customer_id"]!.GetValue<long>();
            var json = new JsonObject
            {
                ["subscription"] = new JsonObject
                {
                    ["id"] = Interlocked.Increment(ref _nextId),
                    ["state"] = "active",
                    ["reference"] = subscriptionReference,
                    ["product_price_in_cents"] = 29900,
                    ["currency"] = "USD",
                    ["next_assessment_at"] = "2030-01-01T00:00:00Z",
                    ["customer"] = new JsonObject { ["id"] = customerId },
                    ["product"] = new JsonObject { ["handle"] = "pro", ["name"] = "Pro Plan", ["interval"] = 1, ["interval_unit"] = "month" }
                }
            }.ToJsonString();
            return _subscriptions.TryAdd(subscriptionReference, (customerId, json)) ? Json(json, HttpStatusCode.Created) : Taken();
        }

        if (path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json"))
        {
            var customerId = long.Parse(path.Split('/')[2]);
            return Json("[" + string.Join(",", _subscriptions.Values.Where(s => s.CustomerId == customerId).Select(s => s.Json)) + "]");
        }

        return Status(HttpStatusCode.NotFound);
    }

    private static string Customer(long id, string reference) =>
        new JsonObject { ["customer"] = new JsonObject { ["id"] = id, ["reference"] = reference } }.ToJsonString();

    private static HttpResponseMessage Taken() =>
        Json("""{"errors":["Reference: must be unique - that value has been taken."]}""", HttpStatusCode.UnprocessableEntity);

    private static HttpResponseMessage Status(HttpStatusCode status) => new(status);

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
}
