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
/// Stands in for Maxio at the HTTP boundary, with the paths and payload shapes of the OpenAPI specification.
/// </summary>
public class FakeMaxioHandler : HttpMessageHandler
{
    private readonly object _sync = new();
    private readonly List<JsonObject> _customers = new();
    private readonly List<JsonObject> _subscriptions = new();

    public List<string> Requests { get; } = new();
    public string? Authorization { get; private set; }
    public JsonNode? LastSubscriptionBody { get; private set; }
    public HttpStatusCode? FailWith { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content == null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        var path = request.RequestUri!.AbsolutePath;
        var query = Uri.UnescapeDataString(request.RequestUri.Query);

        lock (_sync)
        {
            Requests.Add($"{request.Method} {request.RequestUri}");
            Authorization = request.Headers.Authorization?.ToString();

            if (FailWith is { } status) return Json(status, "{}");

            if (path == "/product_families/handle:test-family/products.json")
            {
                return Json(HttpStatusCode.OK, """
                    [{"product":{"id":1,"handle":"pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false,"archived_at":null}},
                     {"product":{"id":2,"handle":"old","name":"Old","price_in_cents":100,"interval":1,"interval_unit":"month","archived_at":"2020-01-01T00:00:00Z"}}]
                    """);
            }

            if (path == "/customers/lookup.json")
            {
                var customer = _customers.FirstOrDefault(c => query == $"?reference={c["reference"]}");
                return customer == null ? Json(HttpStatusCode.NotFound, "") : Json(HttpStatusCode.OK, Wrap("customer", customer));
            }

            if (path == "/customers.json")
            {
                var customer = (JsonObject)body!["customer"]!.DeepClone();
                customer["id"] = _customers.Count + 1;
                _customers.Add(customer);
                return Json(HttpStatusCode.Created, Wrap("customer", customer));
            }

            if (path == "/subscriptions.json")
            {
                LastSubscriptionBody = body;
                var input = body!["subscription"]!;
                var subscription = new JsonObject
                {
                    ["id"] = _subscriptions.Count + 500,
                    ["state"] = "active",
                    ["reference"] = input["reference"]!.DeepClone(),
                    ["product_price_in_cents"] = 29900,
                    ["currency"] = "USD",
                    ["next_assessment_at"] = "2030-02-01T00:00:00-05:00",
                    ["customer"] = new JsonObject { ["id"] = input["customer_id"]!.DeepClone() },
                    ["product"] = new JsonObject { ["handle"] = input["product_handle"]!.DeepClone(), ["name"] = "Pro" }
                };
                _subscriptions.Add(subscription);
                return Json(HttpStatusCode.Created, Wrap("subscription", subscription));
            }

            if (path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json"))
            {
                var customerId = path.Split('/')[2];
                var list = _subscriptions.Where(s => s["customer"]!["id"]!.ToString() == customerId)
                    .Select(s => Wrap("subscription", s));
                return Json(HttpStatusCode.OK, $"[{string.Join(",", list)}]");
            }

            return Json(HttpStatusCode.NotFound, "");
        }
    }

    private static string Wrap(string name, JsonNode node) => $"{{\"{name}\":{node.ToJsonString()}}}";

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
