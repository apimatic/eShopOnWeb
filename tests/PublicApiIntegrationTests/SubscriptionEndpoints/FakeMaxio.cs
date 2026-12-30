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
/// An in-memory stand-in for the Maxio endpoints the integration uses, plugged in under the SDK's own
/// HttpClient so the whole stack (endpoint → service → SDK → wire JSON) runs without a network.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    public const string Family = "test-family";

    private readonly object _lock = new();
    private readonly Dictionary<string, JsonObject> _customersByReference = new();
    private readonly Dictionary<int, JsonObject> _subscriptions = new();
    private int _nextId = 1000;

    public List<JsonObject> Products { get; } =
    [
        Product(1, "pro", "Pro", 29900),
        Product(2, "basic", "Basic", 2900),
        Product(3, "old", "Retired", 100, archived: true),
    ];

    public int CustomerCreates { get; private set; }
    public int SubscriptionCreates { get; private set; }
    public int SubscriptionUpdates { get; private set; }
    public int SubscriptionCancels { get; private set; }
    public List<string> SentCollectionMethods { get; } = new();

    /// <summary>Applies the next subscription create, then drops the connection (an unknown outcome).</summary>
    public bool DropConnectionAfterNextCreate { get; set; }

    /// <summary>When set, the next subscription create is refused with this 422 message.</summary>
    public string? RejectNextCreateWith { get; set; }

    /// <summary>When set, every request answers this status.</summary>
    public HttpStatusCode? FailEverythingWith { get; set; }

    public TimeSpan WriteLatency { get; set; } = TimeSpan.FromMilliseconds(150);

    public int SubscriptionCount { get { lock (_lock) return _subscriptions.Count; } }
    public int CustomerCount { get { lock (_lock) return _customersByReference.Count; } }

    /// <summary>Seeds a subscription for another customer (ownership tests).</summary>
    public int SeedForeignSubscription()
    {
        lock (_lock)
        {
            var customer = new JsonObject { ["id"] = _nextId++, ["reference"] = "someone-else" };
            _customersByReference["someone-else"] = customer;
            return AddSubscription(customer, Products[0], "someone-else:pro:1");
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (FailEverythingWith is { } status)
            return Json(status, new JsonObject { ["errors"] = new JsonArray("forced failure") });

        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
        var method = request.Method.Method;

        if (method is "POST" or "PUT" or "DELETE")
            await Task.Delay(WriteLatency, cancellationToken); // widen race windows

        lock (_lock)
        {
            switch (method)
            {
                case "GET" when path == "/site.json":
                    return Json(HttpStatusCode.OK, new JsonObject { ["site"] = new JsonObject { ["id"] = 1, ["relationship_invoicing_enabled"] = true } });

                case "GET" when path == $"/product_families/handle:{Family}/products.json":
                    var page = int.Parse(query["page"] ?? "1");
                    var products = page == 1 ? Products : [];
                    return Json(HttpStatusCode.OK, new JsonArray(products.Select(p => (JsonNode)new JsonObject { ["product"] = p.DeepClone() }).ToArray()));

                case "GET" when path.StartsWith("/product_families/"):
                    return Json(HttpStatusCode.NotFound, JsonValue.Create("Not Found")!);

                case "GET" when path == "/customers/lookup.json":
                    return _customersByReference.TryGetValue(query["reference"] ?? "", out var found)
                        ? Json(HttpStatusCode.OK, new JsonObject { ["customer"] = found.DeepClone() })
                        : Json(HttpStatusCode.NotFound, new JsonObject { ["errors"] = new JsonArray("Not Found") });

                case "POST" when path == "/customers.json":
                {
                    var c = JsonNode.Parse(body!)!["customer"]!.AsObject();
                    var reference = (string)c["reference"]!;
                    if (_customersByReference.ContainsKey(reference))
                        return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Reference: must be unique - that value has been taken.") });
                    CustomerCreates++;
                    var customer = new JsonObject
                    {
                        ["id"] = _nextId++,
                        ["reference"] = reference,
                        ["email"] = (string?)c["email"],
                        ["first_name"] = (string?)c["first_name"],
                        ["last_name"] = (string?)c["last_name"],
                    };
                    _customersByReference[reference] = customer;
                    return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = customer.DeepClone() });
                }

                case "GET" when path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json"):
                {
                    var customerId = int.Parse(path.Split('/')[2]);
                    var items = _subscriptions.Values.Where(s => (int)s["customer"]!["id"]! == customerId)
                        .Select(s => (JsonNode)new JsonObject { ["subscription"] = s.DeepClone() }).ToArray();
                    return Json(HttpStatusCode.OK, new JsonArray(items));
                }

                case "POST" when path == "/subscriptions.json":
                {
                    var s = JsonNode.Parse(body!)!["subscription"]!.AsObject();
                    var collection = (string?)s["payment_collection_method"];
                    SentCollectionMethods.Add(collection ?? "(none)");
                    if (RejectNextCreateWith is { } message)
                    {
                        RejectNextCreateWith = null;
                        return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray(message) });
                    }
                    if (collection is not ("remittance" or "invoice"))
                        return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("No payment method was on file for the balance") });

                    var product = Products.SingleOrDefault(p => (string)p["handle"]! == (string?)s["product_handle"]);
                    var customer = _customersByReference.Values.SingleOrDefault(c => (int)c["id"]! == (int?)s["customer_id"]);
                    if (product is null || customer is null)
                        return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Product or customer not found") });

                    SubscriptionCreates++;
                    var id = AddSubscription(customer, product, (string?)s["reference"]);
                    if (DropConnectionAfterNextCreate)
                    {
                        DropConnectionAfterNextCreate = false;
                        throw new HttpRequestException("connection reset by peer (simulated)");
                    }
                    return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = _subscriptions[id].DeepClone() });
                }

                case "GET" when path == "/subscriptions/lookup.json":
                {
                    var match = _subscriptions.Values.FirstOrDefault(s => (string?)s["reference"] == query["reference"]);
                    return match is null
                        ? new HttpResponseMessage(HttpStatusCode.NotFound)
                        : Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = match.DeepClone() });
                }

                case "GET" or "PUT" or "DELETE" when path.StartsWith("/subscriptions/"):
                {
                    var id = int.Parse(path.Split('/')[2].Replace(".json", ""));
                    if (!_subscriptions.TryGetValue(id, out var sub))
                        return Json(HttpStatusCode.NotFound, new JsonObject { ["errors"] = new JsonArray("Not Found") });

                    if (method == "PUT")
                    {
                        var u = JsonNode.Parse(body!)!["subscription"]!.AsObject();
                        var product = Products.SingleOrDefault(p => (string)p["handle"]! == (string?)u["product_handle"]);
                        if (product is null)
                            return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Product not found") });
                        if ((string)sub["product"]!["handle"]! == (string)product["handle"]!)
                            return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("The subscription is already on this product") });
                        SubscriptionUpdates++;
                        sub["product"] = product.DeepClone();
                        sub["product_price_in_cents"] = (long)product["price_in_cents"]!;
                    }
                    else if (method == "DELETE")
                    {
                        if ((string)sub["state"]! == "canceled")
                            return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("The subscription is already canceled") });
                        SubscriptionCancels++;
                        sub["state"] = "canceled";
                        sub["canceled_at"] = "2027-01-01T00:00:00+00:00";
                    }
                    return Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = sub.DeepClone() });
                }
            }
        }

        return new HttpResponseMessage(HttpStatusCode.NotImplemented) { Content = new StringContent($"FakeMaxio: no route for {method} {path}") };
    }

    private int AddSubscription(JsonObject customer, JsonObject product, string? reference)
    {
        var id = _nextId++;
        _subscriptions[id] = new JsonObject
        {
            ["id"] = id,
            ["state"] = "active",
            ["reference"] = reference,
            ["product"] = product.DeepClone(),
            ["product_price_in_cents"] = (long)product["price_in_cents"]!,
            ["currency"] = "USD",
            ["current_period_ends_at"] = "2027-01-30T00:00:00+00:00",
            ["next_assessment_at"] = "2027-01-30T00:00:00+00:00",
            ["customer"] = customer.DeepClone(),
        };
        return id;
    }

    private static JsonObject Product(int id, string handle, string name, long cents, bool archived = false) => new()
    {
        ["id"] = id,
        ["handle"] = handle,
        ["name"] = name,
        ["price_in_cents"] = cents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["archived_at"] = archived ? "2026-01-01T00:00:00+00:00" : null,
    };

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode node) => new(status)
    {
        Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json"),
    };
}
