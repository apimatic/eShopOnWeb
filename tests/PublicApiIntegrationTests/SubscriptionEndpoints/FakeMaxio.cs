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
/// A stateful in-memory stand-in for the Maxio Advanced Billing routes the integration uses, plugged in as
/// the primary handler of the SDK's named HttpClient. Lets tests count provider writes and inject faults.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly Dictionary<int, JsonObject> _customers = new();
    private readonly Dictionary<int, JsonObject> _subscriptions = new();
    private int _nextId = 1000;

    public string FamilyHandle { get; set; } = "test-family";
    public List<(HttpMethod Method, string Host, string Path)> Requests { get; } = new();

    /// <summary>The next subscription create is committed, then the connection "drops" before the answer.</summary>
    public bool DropConnectionAfterNextSubscriptionCreate { get; set; }

    /// <summary>Every request fails at the transport level.</summary>
    public bool Unreachable { get; set; }

    public int CustomerCreates => Count(HttpMethod.Post, "/customers.json");
    public int SubscriptionCreates => Count(HttpMethod.Post, "/subscriptions.json");
    public int SubscriptionUpdates => Requests.Count(r => r.Method == HttpMethod.Put);
    public int SubscriptionCancels => Requests.Count(r => r.Method == HttpMethod.Delete);
    public string? LastCollectionMethod { get; private set; }

    private int Count(HttpMethod method, string path) => Requests.Count(r => r.Method == method && r.Path == path);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);

        lock (_gate)
        {
            Requests.Add((request.Method, request.RequestUri.Host, path));
            if (Unreachable) throw new HttpRequestException("connection refused (fake)");
            return Route(request.Method, path, query, body);
        }
    }

    private HttpResponseMessage Route(HttpMethod method, string path, System.Collections.Specialized.NameValueCollection query, string? body)
    {
        var segments = path.Trim('/').Split('/');

        if (method == HttpMethod.Get && path == "/site.json")
        {
            return Json(HttpStatusCode.OK, new JsonObject { ["site"] = new JsonObject { ["id"] = 1, ["relationship_invoicing_enabled"] = true } });
        }

        if (method == HttpMethod.Get && segments.Length == 3 && segments[0] == "product_families" && segments[2] == "products.json")
        {
            if (segments[1] != "handle:" + FamilyHandle) return Json(HttpStatusCode.NotFound, JsonValue.Create("Not Found")!);
            var page = int.Parse(query["page"] ?? "1");
            var items = page == 1
                ? new JsonArray(Wrap(Product(1, "pro-plan", "Pro", 29900, null)), Wrap(Product(2, "basic-plan", "Basic", 2900, null)),
                    Wrap(Product(3, "old-plan", "Old", 100, "2024-01-01T00:00:00-05:00")))
                : new JsonArray();
            return Json(HttpStatusCode.OK, items);
        }

        if (method == HttpMethod.Get && path == "/customers/lookup.json")
        {
            var customer = _customers.Values.FirstOrDefault(c => (string?)c["reference"] == query["reference"]);
            return customer is null
                ? Json(HttpStatusCode.NotFound, new JsonObject { ["errors"] = new JsonArray("Not Found") })
                : Json(HttpStatusCode.OK, new JsonObject { ["customer"] = customer.DeepClone() });
        }

        if (method == HttpMethod.Post && path == "/customers.json")
        {
            var input = JsonNode.Parse(body!)!["customer"]!;
            var reference = (string?)input["reference"];
            if (_customers.Values.Any(c => (string?)c["reference"] == reference))
            {
                return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Reference: must be unique - that value has been taken.") });
            }

            var id = ++_nextId;
            var customer = new JsonObject
            {
                ["id"] = id,
                ["reference"] = reference,
                ["email"] = (string?)input["email"],
                ["first_name"] = (string?)input["first_name"],
                ["last_name"] = (string?)input["last_name"],
            };
            _customers[id] = customer;
            return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = customer.DeepClone() });
        }

        if (method == HttpMethod.Get && segments.Length == 3 && segments[0] == "customers" && segments[2] == "subscriptions.json")
        {
            var customerId = int.Parse(segments[1]);
            var list = new JsonArray(_subscriptions.Values
                .Where(s => (int)s["customer"]!["id"]! == customerId)
                .Select(s => (JsonNode)new JsonObject { ["subscription"] = s.DeepClone() })
                .ToArray());
            return Json(HttpStatusCode.OK, list);
        }

        if (method == HttpMethod.Post && path == "/subscriptions.json")
        {
            var input = JsonNode.Parse(body!)!["subscription"]!;
            LastCollectionMethod = (string?)input["payment_collection_method"];
            if (LastCollectionMethod is null or "automatic")
            {
                return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("No payment method was on file for the $299.00 balance") });
            }

            var handle = (string?)input["product_handle"];
            var product = handle switch
            {
                "pro-plan" => Product(1, "pro-plan", "Pro", 29900, null),
                "basic-plan" => Product(2, "basic-plan", "Basic", 2900, null),
                _ => null,
            };
            if (product is null)
            {
                return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Product must be specified.") });
            }

            var customerId = (int)input["customer_id"]!;
            var id = ++_nextId;
            var subscription = new JsonObject
            {
                ["id"] = id,
                ["state"] = "active",
                ["reference"] = (string?)input["reference"],
                ["currency"] = "USD",
                ["payment_collection_method"] = LastCollectionMethod,
                ["product"] = product,
                ["product_price_in_cents"] = (long)product["price_in_cents"]!,
                ["current_period_ends_at"] = "2027-01-30T12:00:00-05:00",
                ["next_assessment_at"] = "2027-01-30T12:00:00-05:00",
                ["customer"] = _customers[customerId].DeepClone(),
            };
            _subscriptions[id] = subscription;

            if (DropConnectionAfterNextSubscriptionCreate)
            {
                DropConnectionAfterNextSubscriptionCreate = false;
                throw new HttpRequestException("connection reset after commit (fake)");
            }

            return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = subscription.DeepClone() });
        }

        if (segments.Length == 2 && segments[0] == "subscriptions" && segments[1].EndsWith(".json"))
        {
            var id = int.Parse(segments[1][..^5]);
            if (!_subscriptions.TryGetValue(id, out var subscription))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (method == HttpMethod.Put)
            {
                var handle = (string?)JsonNode.Parse(body!)!["subscription"]!["product_handle"];
                subscription["product"] = handle == "pro-plan" ? Product(1, "pro-plan", "Pro", 29900, null) : Product(2, "basic-plan", "Basic", 2900, null);
                subscription["product_price_in_cents"] = (long)subscription["product"]!["price_in_cents"]!;
            }
            else if (method == HttpMethod.Delete)
            {
                if ((string?)subscription["state"] == "canceled")
                {
                    return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("The subscription is already canceled.") });
                }

                subscription["state"] = "canceled";
                subscription["canceled_at"] = "2026-12-30T12:00:00-05:00";
            }

            return Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = subscription.DeepClone() });
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static JsonObject Wrap(JsonObject product) => new() { ["product"] = product };

    private static JsonObject Product(int id, string handle, string name, long priceInCents, string? archivedAt) => new()
    {
        ["id"] = id,
        ["handle"] = handle,
        ["name"] = name,
        ["price_in_cents"] = priceInCents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["archived_at"] = archivedAt,
    };

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode node) => new(status)
    {
        Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json"),
    };
}
