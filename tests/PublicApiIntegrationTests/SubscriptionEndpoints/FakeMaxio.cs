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
/// In-memory stand-in for the Maxio operations the application uses.
/// </summary>
internal class FakeMaxio : HttpMessageHandler
{
    private readonly object _sync = new();
    private readonly Dictionary<string, int> _customers = new();
    private readonly List<(int CustomerId, JsonObject Subscription)> _subscriptions = new();
    private int _nextId = 1000;

    public int CustomerCount => _customers.Count;
    public int SubscriptionCount => _subscriptions.Count;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);

        lock (_sync)
        {
            if (path == "/product_families/handle:test-family/products.json")
            {
                return Json("""
                    [{"product":{"handle":"test-pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}},
                     {"product":{"handle":"test-basic","name":"Basic","price_in_cents":2900,"interval":1,"interval_unit":"month"}}]
                    """);
            }

            if (path == "/customers/lookup.json")
            {
                var reference = Uri.UnescapeDataString(request.RequestUri.Query.Split('=')[1]);
                return _customers.TryGetValue(reference, out var id)
                    ? Json($$$"""{"customer":{"id":{{{id}}}}}""")
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (path == "/customers.json")
            {
                var reference = JsonNode.Parse(body!)!["customer"]!["reference"]!.GetValue<string>();
                _customers.Add(reference, ++_nextId);
                return Json($$$"""{"customer":{"id":{{{_nextId}}}}}""", HttpStatusCode.Created);
            }

            if (path == "/subscriptions.json")
            {
                var requested = JsonNode.Parse(body!)!["subscription"]!;
                var handle = requested["product_handle"]!.GetValue<string>();
                var subscription = new JsonObject
                {
                    ["id"] = ++_nextId,
                    ["state"] = "active",
                    ["reference"] = requested["reference"]!.GetValue<string>(),
                    ["product_price_in_cents"] = handle == "test-pro" ? 29900 : 2900,
                    ["currency"] = "USD",
                    ["next_assessment_at"] = "2027-01-31T00:00:00Z",
                    ["product"] = new JsonObject { ["handle"] = handle, ["name"] = handle }
                };
                _subscriptions.Add((requested["customer_id"]!.GetValue<int>(), subscription));
                return Json(Envelope(subscription), HttpStatusCode.Created);
            }

            if (path.StartsWith("/customers/", StringComparison.Ordinal))
            {
                var customerId = int.Parse(path.Split('/')[2]);
                return Json("[" + string.Join(",",
                    _subscriptions.Where(s => s.CustomerId == customerId).Select(s => Envelope(s.Subscription))) + "]");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private static string Envelope(JsonObject subscription) =>
        $$"""{"subscription":{{subscription.ToJsonString()}}}""";

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
