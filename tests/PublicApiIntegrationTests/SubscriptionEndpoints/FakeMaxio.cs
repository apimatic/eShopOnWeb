using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Stands in for the Maxio server, using the request and response shapes of the OpenAPI
/// specification, so the whole stack above the network is exercised.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly Dictionary<string, (long Id, string Reference)> _customers = new();
    private readonly List<(long CustomerId, string Reference, JsonObject Json)> _subscriptions = new();
    private long _nextId = 1000;

    public int CustomerCount { get { lock (_gate) return _customers.Count; } }
    public int SubscriptionCount { get { lock (_gate) return _subscriptions.Count; } }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));

        lock (_gate)
        {
            if (path == "/product_families/handle:test-family/products.json")
            {
                return Json(HttpStatusCode.OK, new JsonArray(Product("test-pro", "Pro", 29900), Product("test-basic", "Basic", 2900)));
            }
            if (path == "/customers/lookup.json")
            {
                var reference = Uri.UnescapeDataString(request.RequestUri.Query["?reference=".Length..]);
                return _customers.TryGetValue(reference, out var found)
                    ? Json(HttpStatusCode.OK, Customer(found.Id, found.Reference))
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            if (path == "/customers.json")
            {
                var reference = (string)body!["customer"]!["reference"]!;
                if (_customers.ContainsKey(reference)) return Taken();
                _customers[reference] = (_nextId++, reference);
                return Json(HttpStatusCode.Created, Customer(_customers[reference].Id, reference));
            }
            if (path == "/site.json")
            {
                return Json(HttpStatusCode.OK, new JsonObject { ["site"] = new JsonObject { ["relationship_invoicing_enabled"] = true } });
            }
            if (path == "/subscriptions.json")
            {
                var sent = body!["subscription"]!;
                var reference = (string)sent["reference"]!;
                if (_subscriptions.Any(s => s.Reference == reference)) return Taken();

                var handle = (string)sent["product_handle"]!;
                var subscription = new JsonObject
                {
                    ["id"] = _nextId++,
                    ["state"] = "active",
                    ["reference"] = reference,
                    ["product_price_in_cents"] = handle == "test-pro" ? 29900 : 2900,
                    ["currency"] = "USD",
                    ["next_assessment_at"] = "2030-02-01T00:00:00Z",
                    ["created_at"] = "2030-01-01T00:00:00Z",
                    ["product"] = Product(handle, handle == "test-pro" ? "Pro" : "Basic", 0)["product"]!.DeepClone()
                };
                _subscriptions.Add(((long)sent["customer_id"]!, reference, subscription));
                return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = subscription.DeepClone() });
            }
            if (path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json"))
            {
                var customerId = long.Parse(path.Split('/')[2]);
                return Json(HttpStatusCode.OK, new JsonArray(_subscriptions
                    .Where(s => s.CustomerId == customerId)
                    .Select(s => (JsonNode)new JsonObject { ["subscription"] = s.Json.DeepClone() })
                    .ToArray()));
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private static JsonObject Product(string handle, string name, long price) => new()
    {
        ["product"] = new JsonObject
        {
            ["handle"] = handle,
            ["name"] = name,
            ["price_in_cents"] = price,
            ["interval"] = 1,
            ["interval_unit"] = "month",
            ["require_credit_card"] = false,
            ["archived_at"] = null
        }
    };

    private static JsonObject Customer(long id, string reference) =>
        new() { ["customer"] = new JsonObject { ["id"] = id, ["reference"] = reference } };

    private static HttpResponseMessage Taken() => Json(HttpStatusCode.UnprocessableEntity,
        new JsonObject { ["errors"] = new JsonArray("Reference: must be unique - that value has been taken.") });

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) =>
        new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
}
