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
/// Stands in for Maxio at the HTTP level, so the tests run offline through the real client.
/// </summary>
internal class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly Dictionary<string, long> _customers = new();
    private readonly List<(long CustomerId, JsonObject Subscription)> _subscriptions = new();

    public int CustomerCount { get { lock (_gate) return _customers.Count; } }
    public int SubscriptionCount { get { lock (_gate) return _subscriptions.Count; } }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content is null
            ? null
            : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));

        lock (_gate)
        {
            if (request.Method == HttpMethod.Get && path == "/product_families/handle:test-family/products.json")
            {
                return Json(HttpStatusCode.OK, new JsonArray(Wrap("product", Product("test-pro", 29900))));
            }

            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                var reference = HttpUtility.ParseQueryString(request.RequestUri.Query)["reference"]!;
                return _customers.TryGetValue(reference, out var id)
                    ? Json(HttpStatusCode.OK, Wrap("customer", Customer(id, reference)))
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (request.Method == HttpMethod.Post && path == "/customers.json")
            {
                var reference = (string)body!["customer"]!["reference"]!;
                var id = _customers.Count + 1;
                _customers.Add(reference, id);
                return Json(HttpStatusCode.Created, Wrap("customer", Customer(id, reference)));
            }

            if (request.Method == HttpMethod.Get && path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json"))
            {
                var customerId = long.Parse(path.Split('/')[2]);
                return Json(HttpStatusCode.OK, new JsonArray(_subscriptions
                    .Where(s => s.CustomerId == customerId)
                    .Select(s => (JsonNode)Wrap("subscription", s.Subscription.DeepClone()))
                    .ToArray()));
            }

            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                var requested = body!["subscription"]!;
                var subscription = new JsonObject
                {
                    ["id"] = _subscriptions.Count + 1,
                    ["state"] = "active",
                    ["product_price_in_cents"] = 29900,
                    ["currency"] = "USD",
                    ["next_assessment_at"] = "2030-01-01T00:00:00Z",
                    ["reference"] = (string)requested["reference"]!,
                    ["product"] = Product((string)requested["product_handle"]!, 29900)
                };
                _subscriptions.Add(((long)requested["customer_id"]!, subscription));
                return Json(HttpStatusCode.Created, Wrap("subscription", subscription.DeepClone()));
            }

            throw new InvalidOperationException($"Unexpected call: {request.Method} {path}");
        }
    }

    private static JsonObject Wrap(string name, JsonNode value) => new() { [name] = value };

    private static JsonObject Customer(long id, string reference) => new() { ["id"] = id, ["reference"] = reference };

    private static JsonObject Product(string handle, int price) => new()
    {
        ["handle"] = handle,
        ["name"] = handle,
        ["price_in_cents"] = price,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["require_credit_card"] = false
    };

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) => new(status)
    {
        Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
    };
}
