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
/// An in-memory stand-in for the handful of Maxio Advanced Billing routes the integration calls. It sits
/// below the SDK as the primary handler of the SDK's named HttpClient, so the real SDK client, retries and
/// error handling are exercised end to end.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly List<JsonObject> _customers = new();
    private readonly List<JsonObject> _subscriptions = new();
    private int _nextId = 1000;

    public const string FamilyHandle = "test-family";

    public int CustomerCreates { get; private set; }
    public int SubscriptionCreates { get; private set; }
    public List<string> SubscriptionBodies { get; } = new();

    /// <summary>Delay before a create answers, so concurrent callers overlap.</summary>
    public TimeSpan WriteLatency { get; set; } = TimeSpan.FromMilliseconds(150);

    /// <summary>The next subscription create is recorded, then the connection "drops".</summary>
    public bool DropConnectionAfterNextSubscriptionCreate { get; set; }

    /// <summary>When set, subscription creates are refused with 422 and these errors.</summary>
    public string[]? RejectSubscriptionsWith { get; set; }

    public bool RelationshipInvoicing { get; set; } = true;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);

        if (request.Method == HttpMethod.Get && path == $"/product_families/handle:{FamilyHandle}/products.json")
        {
            var page = int.Parse(query["page"] ?? "1");
            var products = page > 1 ? new JsonArray() : new JsonArray
            {
                new JsonObject { ["product"] = Product("pro", "Pro", 29900, requireCard: false) },
                new JsonObject { ["product"] = Product("basic", "Basic", 2900, requireCard: false) },
                new JsonObject { ["product"] = Product("carded", "Carded", 1000, requireCard: true) },
            };
            return Json(HttpStatusCode.OK, products);
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/product_families/", StringComparison.Ordinal))
        {
            return Json(HttpStatusCode.NotFound, JsonValue.Create("Not Found")!);
        }

        if (request.Method == HttpMethod.Get && path == "/site.json")
        {
            return Json(HttpStatusCode.OK, new JsonObject
            {
                ["site"] = new JsonObject
                {
                    ["id"] = 1,
                    ["subdomain"] = "test-site",
                    ["test"] = true,
                    ["relationship_invoicing_enabled"] = RelationshipInvoicing,
                },
            });
        }

        if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
        {
            lock (_gate)
            {
                var found = _customers.FirstOrDefault(c => (string?)c["reference"] == query["reference"]);
                return found is null
                    ? Json(HttpStatusCode.NotFound, new JsonObject())
                    : Json(HttpStatusCode.OK, new JsonObject { ["customer"] = found.DeepClone() });
            }
        }

        if (request.Method == HttpMethod.Post && path == "/customers.json")
        {
            await Task.Delay(WriteLatency, cancellationToken);
            var input = JsonNode.Parse(body!)!["customer"]!;
            lock (_gate)
            {
                CustomerCreates++;
                if (_customers.Any(c => (string?)c["reference"] == (string?)input["reference"]))
                {
                    return Json((HttpStatusCode)422, new JsonObject { ["errors"] = new JsonArray("Reference must be unique") });
                }

                var customer = new JsonObject
                {
                    ["id"] = ++_nextId,
                    ["reference"] = (string?)input["reference"],
                    ["email"] = (string?)input["email"],
                    ["first_name"] = (string?)input["first_name"],
                    ["last_name"] = (string?)input["last_name"],
                };
                _customers.Add(customer);
                return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = customer.DeepClone() });
            }
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/customers/", StringComparison.Ordinal) && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
        {
            var customerId = int.Parse(path.Split('/')[2]);
            lock (_gate)
            {
                var rows = new JsonArray(_subscriptions
                    .Where(s => (int)s["customer"]!["id"]! == customerId)
                    .Select(s => (JsonNode)new JsonObject { ["subscription"] = s.DeepClone() })
                    .ToArray());
                return Json(HttpStatusCode.OK, rows);
            }
        }

        if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
        {
            await Task.Delay(WriteLatency, cancellationToken);
            var input = JsonNode.Parse(body!)!["subscription"]!;
            JsonObject created;
            bool drop;
            lock (_gate)
            {
                SubscriptionCreates++;
                SubscriptionBodies.Add(body!);
                if (RejectSubscriptionsWith is { } errors)
                {
                    return Json((HttpStatusCode)422, new JsonObject { ["errors"] = new JsonArray(errors.Select(e => (JsonNode)JsonValue.Create(e)!).ToArray()) });
                }

                var customer = _customers.Single(c => (int)c["id"]! == (int)input["customer_id"]!);
                var handle = (string)input["product_handle"]!;
                created = new JsonObject
                {
                    ["id"] = ++_nextId,
                    ["state"] = "active",
                    ["reference"] = (string?)input["reference"],
                    ["product_price_in_cents"] = handle == "pro" ? 29900 : 2900,
                    ["balance_in_cents"] = handle == "pro" ? 29900 : 2900,
                    ["currency"] = "USD",
                    ["payment_collection_method"] = (string?)input["payment_collection_method"],
                    ["created_at"] = "2026-12-12T10:00:00-05:00",
                    ["next_assessment_at"] = "2027-01-12T10:00:00-05:00",
                    ["current_period_ends_at"] = "2027-01-12T10:00:00-05:00",
                    ["customer"] = new JsonObject { ["id"] = (int)customer["id"]!, ["reference"] = (string?)customer["reference"] },
                    ["product"] = Product(handle, handle, handle == "pro" ? 29900 : 2900, requireCard: false),
                };
                _subscriptions.Add(created);
                drop = DropConnectionAfterNextSubscriptionCreate;
                DropConnectionAfterNextSubscriptionCreate = false;
            }

            if (drop)
            {
                throw new HttpRequestException("connection reset after the provider committed the write");
            }

            return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = created.DeepClone() });
        }

        return Json(HttpStatusCode.NotFound, new JsonObject { ["errors"] = new JsonArray($"no fake route for {request.Method} {path}") });
    }

    private static JsonObject Product(string handle, string name, long priceInCents, bool requireCard) => new()
    {
        ["id"] = handle.GetHashCode() & 0xFFFF,
        ["handle"] = handle,
        ["name"] = name,
        ["price_in_cents"] = priceInCents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["require_credit_card"] = requireCard,
        ["product_family"] = new JsonObject { ["handle"] = FamilyHandle },
    };

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode node) => new(status)
    {
        Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json"),
    };
}
