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
using System.Web;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// An in-memory stand-in for the Maxio endpoints the integration uses, plugged in below the SDK through its
/// HttpClient seam. It keeps customers and subscriptions keyed by reference, so the tests can assert what
/// the provider ends up holding (one record per key) and how many writes reached it.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _sync = new();
    private readonly Dictionary<string, JsonObject> _customersByReference = new();
    private readonly Dictionary<string, JsonObject> _subscriptionsByReference = new();
    private int _nextId = 1000;

    public List<(HttpMethod Method, string Path)> Requests { get; } = new();

    /// <summary>Products returned for the configured family (handle, price in cents, archived?).</summary>
    public List<(string Handle, long PriceInCents, bool Archived)> Products { get; } = new()
    {
        ("basic-plan", 2900, false),
        ("eshop-pro", 29900, false),
        ("old-plan", 1000, true),
    };

    /// <summary>Delay inside POST /subscriptions.json, so concurrent callers really overlap.</summary>
    public TimeSpan SubscriptionWriteDelay { get; set; } = TimeSpan.FromMilliseconds(300);

    /// <summary>When set, POST /subscriptions.json records the subscription and then drops the connection.</summary>
    public bool DropConnectionAfterSubscriptionWrite { get; set; }

    /// <summary>When set, POST /subscriptions.json answers 422 with this message and records nothing.</summary>
    public string? RejectSubscriptionWith { get; set; }

    public int Count(HttpMethod method, string path)
    {
        lock (_sync) return Requests.Count(r => r.Method == method && r.Path == path);
    }

    public int CustomerCount
    {
        get { lock (_sync) return _customersByReference.Count; }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_sync) Requests.Add((request.Method, path));

        if (request.Method == HttpMethod.Get && path == "/site.json")
            return Json(HttpStatusCode.OK, new JsonObject { ["site"] = new JsonObject { ["relationship_invoicing_enabled"] = true } });

        if (request.Method == HttpMethod.Get && path == "/product_families/handle:test-family/products.json")
            return ListProducts(int.Parse(query["page"] ?? "1"), int.Parse(query["per_page"] ?? "20"));

        if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
        {
            lock (_sync)
            {
                return _customersByReference.TryGetValue(query["reference"]!, out var customer)
                    ? Json(HttpStatusCode.OK, new JsonObject { ["customer"] = customer.DeepClone() })
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        if (request.Method == HttpMethod.Post && path == "/customers.json")
        {
            var input = JsonNode.Parse(body!)!["customer"]!.AsObject();
            var reference = (string)input["reference"]!;
            lock (_sync)
            {
                if (_customersByReference.ContainsKey(reference))
                    return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Reference: must be unique - that value has been taken.") });

                var customer = new JsonObject
                {
                    ["id"] = _nextId++,
                    ["reference"] = reference,
                    ["email"] = (string?)input["email"],
                    ["first_name"] = (string?)input["first_name"],
                    ["last_name"] = (string?)input["last_name"],
                };
                _customersByReference[reference] = customer;
                return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = customer.DeepClone() });
            }
        }

        if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
        {
            lock (_sync)
            {
                return _subscriptionsByReference.TryGetValue(query["reference"]!, out var subscription)
                    ? Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = subscription.DeepClone() })
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
        {
            await Task.Delay(SubscriptionWriteDelay, cancellationToken);
            if (RejectSubscriptionWith is { } rejection)
                return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray(rejection) });

            var input = JsonNode.Parse(body!)!["subscription"]!.AsObject();
            JsonObject subscription;
            lock (_sync)
            {
                // Like the real provider in this test: references are not deduplicated here, so a second
                // POST would create a second record — the integration must never send one.
                var reference = (string)input["reference"]!;
                var handle = (string)input["product_handle"]!;
                var price = Products.Single(p => p.Handle == handle).PriceInCents;
                subscription = new JsonObject
                {
                    ["id"] = _nextId++,
                    ["state"] = "active",
                    ["reference"] = reference,
                    ["product_price_in_cents"] = price,
                    ["currency"] = "USD",
                    ["payment_collection_method"] = (string?)input["payment_collection_method"],
                    ["current_period_ends_at"] = "2030-02-01T00:00:00+00:00",
                    ["next_assessment_at"] = "2030-02-01T00:00:00+00:00",
                    ["created_at"] = "2030-01-01T00:00:00+00:00",
                    ["product"] = new JsonObject { ["handle"] = handle, ["name"] = handle, ["price_in_cents"] = price, ["interval"] = 1, ["interval_unit"] = "month" },
                    ["customer"] = new JsonObject { ["id"] = (int)input["customer_id"]! },
                };
                _subscriptionsByReference[reference + "#" + _nextId] = subscription; // count every record created
                _subscriptionsByReference[reference] = subscription;
            }

            if (DropConnectionAfterSubscriptionWrite)
                throw new HttpRequestException("connection reset by peer (simulated, after the provider acted)");

            return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = subscription.DeepClone() });
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json"))
        {
            var customerId = int.Parse(path.Split('/')[2]);
            lock (_sync)
            {
                var items = new JsonArray(_subscriptionsByReference
                    .Where(kv => !kv.Key.Contains('#') && (int)kv.Value["customer"]!["id"]! == customerId)
                    .Select(kv => (JsonNode)new JsonObject { ["subscription"] = kv.Value.DeepClone() })
                    .ToArray());
                return Json(HttpStatusCode.OK, items);
            }
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent($"FakeMaxio: no route for {request.Method} {path}") };
    }

    /// <summary>Subscription records actually created (each POST that landed creates one).</summary>
    public int SubscriptionsCreated
    {
        get { lock (_sync) return _subscriptionsByReference.Keys.Count(k => k.Contains('#')); }
    }

    private HttpResponseMessage ListProducts(int page, int perPage)
    {
        var items = Products.Skip((page - 1) * perPage).Take(perPage).Select((p, i) => (JsonNode)new JsonObject
        {
            ["product"] = new JsonObject
            {
                ["id"] = 500 + i + (page - 1) * perPage,
                ["handle"] = p.Handle,
                ["name"] = p.Handle.ToUpperInvariant(),
                ["price_in_cents"] = p.PriceInCents,
                ["interval"] = 1,
                ["interval_unit"] = "month",
                ["archived_at"] = p.Archived ? "2029-01-01T00:00:00+00:00" : null,
            },
        }).ToArray();
        return Json(HttpStatusCode.OK, new JsonArray(items));
    }

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) => new(status)
    {
        Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
    };
}
