using System;
using System.Collections.Concurrent;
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
/// A stateful stand-in for a Maxio site. Like the real one, it takes a while to create a subscription,
/// and meanwhile refuses its reference to others while a lookup finds nothing, or a pending subscription.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    private readonly ConcurrentDictionary<string, JsonObject> _customers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _subscriptionReferences = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<JsonObject> _subscriptions = new();
    private int _lastId = 1000;

    public bool IsDown { get; set; }
    public int CustomerCount => _customers.Count;
    public int SubscriptionCount { get { lock (_subscriptions) { return _subscriptions.Count; } } }

    public void CancelAll()
    {
        lock (_subscriptions)
        {
            _subscriptions.ForEach(s => s["state"] = "canceled");
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (IsDown)
        {
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }

        var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));

        switch ($"{request.Method} {request.RequestUri.AbsolutePath}")
        {
            case "GET /site.json":
                return Json(HttpStatusCode.OK, """{"site":{"currency":"USD"}}""");

            case "GET /product_families/handle:test-family/products.json":
                return Json(HttpStatusCode.OK, $"[{Wrap("product", Product("gold", 29900, false))},{Wrap("product", Product("card-only", 100, true))}]");

            case "GET /customers/lookup.json":
                return _customers.TryGetValue(query["reference"]!, out var customer)
                    ? Json(HttpStatusCode.OK, Wrap("customer", customer))
                    : new HttpResponseMessage(HttpStatusCode.NotFound);

            case "POST /customers.json":
                var newCustomer = body!["customer"]!.DeepClone().AsObject();
                newCustomer["id"] = Interlocked.Increment(ref _lastId);
                return _customers.TryAdd((string)newCustomer["reference"]!, newCustomer)
                    ? Json(HttpStatusCode.OK, Wrap("customer", newCustomer))
                    : ReferenceTaken();

            case "GET /subscriptions.json":
                return Json(HttpStatusCode.OK, "[" + string.Join(",",
                    Find(s => (string)query["customer_id"]! == s["customer"]!["id"]!.ToString()).Select(s => Wrap("subscription", s))) + "]");

            case "GET /subscriptions/lookup.json":
                var found = Find(s => string.Equals((string)s["reference"]!, query["reference"], StringComparison.OrdinalIgnoreCase)).SingleOrDefault();
                return found is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Json(HttpStatusCode.OK, Wrap("subscription", found));

            case "POST /subscriptions.json":
                var signup = body!["subscription"]!;
                if (!_subscriptionReferences.TryAdd((string)signup["reference"]!, 0))
                {
                    return ReferenceTaken();
                }

                await Task.Delay(150, cancellationToken);
                var subscription = new JsonObject
                {
                    ["id"] = Interlocked.Increment(ref _lastId),
                    ["state"] = "pending",
                    ["reference"] = (string)signup["reference"]!,
                    ["product_price_in_cents"] = 29900,
                    ["currency"] = "USD",
                    ["created_at"] = DateTimeOffset.UtcNow.ToString("O"),
                    ["customer"] = new JsonObject { ["id"] = (long)signup["customer_id"]! },
                    ["product"] = Product((string)signup["product_handle"]!, 29900, false)
                };
                lock (_subscriptions)
                {
                    _subscriptions.Add(subscription);
                }

                await Task.Delay(150, cancellationToken);
                lock (_subscriptions)
                {
                    subscription["state"] = "active";
                    subscription["next_assessment_at"] = "2030-02-01T00:00:00Z";
                }
                return Json(HttpStatusCode.Created, Wrap("subscription", subscription));

            default:
                throw new InvalidOperationException($"Unexpected request to Maxio: {request.Method} {request.RequestUri}");
        }
    }

    private List<JsonObject> Find(Func<JsonObject, bool> predicate)
    {
        lock (_subscriptions)
        {
            return _subscriptions.Where(predicate).Select(s => s.DeepClone().AsObject()).ToList();
        }
    }

    private static JsonObject Product(string handle, long price, bool requireCard) => new()
    {
        ["name"] = handle,
        ["handle"] = handle,
        ["price_in_cents"] = price,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["require_credit_card"] = requireCard
    };

    private static string Wrap(string name, JsonObject value) => $"{{\"{name}\":{value.ToJsonString()}}}";

    private static HttpResponseMessage ReferenceTaken() =>
        Json(HttpStatusCode.UnprocessableEntity, """{"errors":["Reference: must be unique - that value has been taken."]}""");

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
