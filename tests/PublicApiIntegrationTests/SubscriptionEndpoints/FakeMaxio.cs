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
/// Stands in for Maxio at the HTTP level, so the tests never touch a real site. It mirrors the behaviour
/// the integration relies on, including unique customer and subscription references.
/// </summary>
internal sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _sync = new();
    private readonly Dictionary<string, long> _customers = new();
    private readonly List<(long CustomerId, JsonObject Subscription)> _subscriptions = new();

    public int CustomerCount { get { lock (_sync) return _customers.Count; } }
    public int SubscriptionCount { get { lock (_sync) return _subscriptions.Count; } }

    /// <summary>When set, every call answers with this status.</summary>
    public HttpStatusCode? Outage { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Outage is { } outage) return Json(outage, new JsonObject());

        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        await Task.Delay(20, cancellationToken); // Let concurrent requests overlap.

        lock (_sync)
        {
            if (path.EndsWith("/products.json"))
            {
                return Json(HttpStatusCode.OK, new JsonArray(Product("plan-basic", 2900), Product("plan-pro", 29900)));
            }

            if (path.EndsWith("/customers/lookup.json"))
            {
                var reference = Uri.UnescapeDataString(request.RequestUri.Query.Split("reference=")[1]);
                return _customers.TryGetValue(reference, out var found)
                    ? Json(HttpStatusCode.OK, Customer(found))
                    : Json(HttpStatusCode.NotFound, new JsonObject());
            }

            if (path.EndsWith("/customers.json"))
            {
                var reference = body!["customer"]!["reference"]!.GetValue<string>();
                if (_customers.ContainsKey(reference)) return ReferenceTaken();
                _customers[reference] = 1000 + _customers.Count;
                return Json(HttpStatusCode.Created, Customer(_customers[reference]));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                var input = body!["subscription"]!;
                var reference = input["reference"]!.GetValue<string>();
                if (_subscriptions.Any(s => s.Subscription["reference"]!.GetValue<string>() == reference)) return ReferenceTaken();

                var handle = input["product_handle"]!.GetValue<string>();
                var subscription = new JsonObject
                {
                    ["id"] = 5000 + _subscriptions.Count,
                    ["reference"] = reference,
                    ["state"] = "active",
                    ["currency"] = "USD",
                    ["product_price_in_cents"] = handle == "plan-pro" ? 29900 : 2900,
                    ["next_assessment_at"] = "2030-02-01T00:00:00+00:00",
                    ["created_at"] = "2030-01-01T00:00:00+00:00",
                    ["payment_collection_method"] = input["payment_collection_method"]!.GetValue<string>(),
                    ["product"] = Product(handle, handle == "plan-pro" ? 29900 : 2900)["product"]!.DeepClone()
                };
                _subscriptions.Add((input["customer_id"]!.GetValue<long>(), subscription));
                return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = subscription.DeepClone() });
            }

            // customers/{id}/subscriptions.json
            var customerId = long.Parse(path.Split('/')[^2]);
            return Json(HttpStatusCode.OK, new JsonArray(_subscriptions
                .Where(s => s.CustomerId == customerId)
                .Select(s => (JsonNode)new JsonObject { ["subscription"] = s.Subscription.DeepClone() })
                .ToArray()));
        }
    }

    private static JsonObject Product(string handle, int price) => new()
    {
        ["product"] = new JsonObject
        {
            ["handle"] = handle,
            ["name"] = handle,
            ["price_in_cents"] = price,
            ["interval"] = 1,
            ["interval_unit"] = "month",
            ["require_credit_card"] = false
        }
    };

    private static JsonObject Customer(long id) => new() { ["customer"] = new JsonObject { ["id"] = id } };

    private static HttpResponseMessage ReferenceTaken() => Json(HttpStatusCode.UnprocessableEntity,
        new JsonObject { ["errors"] = new JsonArray("Reference: must be unique - that value has been taken.") });

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) => new(status)
    {
        Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
    };
}
