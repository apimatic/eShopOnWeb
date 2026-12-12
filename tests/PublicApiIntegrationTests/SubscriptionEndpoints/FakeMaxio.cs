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
/// An in-memory stand-in for the Maxio Advanced Billing API, plugged in under the SDK's HttpClient.
/// It keeps customers and subscriptions keyed by reference (as Maxio does), counts writes, and can
/// inject faults: a refused create, or a create that lands and then loses its connection.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly Dictionary<string, JsonObject> _customersByRef = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonObject> _subscriptionsByRef = new(StringComparer.Ordinal);
    private int _nextId = 1000;

    public List<JsonObject> Products { get; } = new()
    {
        Product(1, "pro", "Pro", 29900),
        Product(2, "basic", "Basic", 2900),
    };

    /// <summary>The architecture the site reports (true = Relationship Invoicing).</summary>
    public bool? RelationshipInvoicing { get; set; } = true;

    public int CustomerCreates { get; private set; }
    public int SubscriptionCreates { get; private set; }
    public int SiteReads { get; private set; }
    public List<string> SubscriptionCreateBodies { get; } = new();

    /// <summary>When set, a subscription create is refused with 422 and these errors.</summary>
    public string[]? RejectSubscriptionCreateWith { get; set; }

    /// <summary>When set, the next subscription create is applied and then the connection drops.</summary>
    public bool DropNextSubscriptionCreateAfterApplying { get; set; }

    /// <summary>Delay inside a create, to widen race windows.</summary>
    public TimeSpan CreateDelay { get; set; } = TimeSpan.Zero;

    public IReadOnlyCollection<JsonObject> Subscriptions
    {
        get { lock (_gate) return _subscriptionsByRef.Values.ToList(); }
    }

    public static JsonObject Product(int id, string handle, string name, long priceInCents, bool archived = false) => new()
    {
        ["id"] = id,
        ["handle"] = handle,
        ["name"] = name,
        ["price_in_cents"] = priceInCents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["archived_at"] = archived ? "2024-01-01T00:00:00-05:00" : null,
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);

        if (request.Method == HttpMethod.Get && path.EndsWith("/products.json") && path.Contains("/product_families/"))
        {
            var page = int.TryParse(query["page"], out var p) ? p : 1;
            var perPage = int.TryParse(query["per_page"], out var pp) ? pp : 20;
            var items = Products.Skip((page - 1) * perPage).Take(perPage)
                .Select(product => new JsonObject { ["product"] = product.DeepClone() });
            return Json(HttpStatusCode.OK, new JsonArray(items.ToArray<JsonNode?>()));
        }

        if (request.Method == HttpMethod.Get && path.EndsWith("/site.json"))
        {
            lock (_gate) SiteReads++;
            return Json(HttpStatusCode.OK, new JsonObject
            {
                ["site"] = new JsonObject
                {
                    ["id"] = 1,
                    ["subdomain"] = "fake",
                    ["relationship_invoicing_enabled"] = RelationshipInvoicing,
                },
            });
        }

        if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json"))
        {
            lock (_gate)
            {
                return _customersByRef.TryGetValue(query["reference"] ?? "", out var c)
                    ? Json(HttpStatusCode.OK, new JsonObject { ["customer"] = c.DeepClone() })
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
        {
            await Task.Delay(CreateDelay, cancellationToken);
            var customer = JsonNode.Parse(body!)!["customer"]!.AsObject();
            var reference = (string)customer["reference"]!;
            lock (_gate)
            {
                CustomerCreates++;
                if (_customersByRef.ContainsKey(reference))
                {
                    return Json(HttpStatusCode.UnprocessableEntity,
                        new JsonObject { ["errors"] = new JsonArray("Reference: must be unique - that value has been taken.") });
                }
                var stored = new JsonObject
                {
                    ["id"] = _nextId++,
                    ["reference"] = reference,
                    ["email"] = (string?)customer["email"],
                    ["first_name"] = (string?)customer["first_name"],
                    ["last_name"] = (string?)customer["last_name"],
                };
                _customersByRef[reference] = stored;
                return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = stored.DeepClone() });
            }
        }

        if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions/lookup.json"))
        {
            lock (_gate)
            {
                return _subscriptionsByRef.TryGetValue(query["reference"] ?? "", out var s)
                    ? Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = s.DeepClone() })
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
        {
            await Task.Delay(CreateDelay, cancellationToken);
            var sub = JsonNode.Parse(body!)!["subscription"]!.AsObject();
            var reference = (string)sub["reference"]!;
            bool drop;
            JsonObject stored;
            lock (_gate)
            {
                SubscriptionCreates++;
                SubscriptionCreateBodies.Add(body!);
                if (RejectSubscriptionCreateWith is { } errors)
                {
                    return Json(HttpStatusCode.UnprocessableEntity,
                        new JsonObject { ["errors"] = new JsonArray(errors.Select(e => (JsonNode?)e).ToArray()) });
                }
                var product = Products.First(p => (string)p["handle"]! == (string)sub["product_handle"]!);
                var customer = _customersByRef.Values.First(c => (int)c["id"]! == (int)sub["customer_id"]!);
                stored = new JsonObject
                {
                    ["id"] = _nextId++,
                    ["state"] = "active",
                    ["reference"] = reference,
                    ["product"] = product.DeepClone(),
                    ["product_price_in_cents"] = (long)product["price_in_cents"]!,
                    ["currency"] = "USD",
                    ["current_period_ends_at"] = "2027-01-12T10:00:00-05:00",
                    ["next_assessment_at"] = "2027-01-12T10:00:00-05:00",
                    ["activated_at"] = "2026-12-12T10:00:00-05:00",
                    ["created_at"] = "2026-12-12T10:00:00-05:00",
                    ["customer"] = customer.DeepClone(),
                };
                _subscriptionsByRef[reference] = stored;
                drop = DropNextSubscriptionCreateAfterApplying;
                DropNextSubscriptionCreateAfterApplying = false;
            }
            if (drop)
                throw new HttpRequestException("connection reset after the write was applied");
            return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = stored.DeepClone() });
        }

        var customerSubs = System.Text.RegularExpressions.Regex.Match(path, @"/customers/(\d+)/subscriptions\.json$");
        if (request.Method == HttpMethod.Get && customerSubs.Success)
        {
            var id = int.Parse(customerSubs.Groups[1].Value);
            lock (_gate)
            {
                var items = _subscriptionsByRef.Values
                    .Where(s => (int)s["customer"]!["id"]! == id)
                    .Select(s => (JsonNode?)new JsonObject { ["subscription"] = s.DeepClone() })
                    .ToArray();
                return Json(HttpStatusCode.OK, new JsonArray(items));
            }
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode node) => new(status)
    {
        Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json"),
    };
}
