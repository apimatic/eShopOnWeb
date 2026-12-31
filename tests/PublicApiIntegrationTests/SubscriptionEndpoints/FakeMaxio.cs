using System;
using System.Collections.Concurrent;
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
/// In-memory stand-in for the Maxio operations the integration uses, following maxio-spec/ and the
/// behaviour observed on the sandbox (references are unique and never freed).
/// </summary>
internal class FakeMaxio : HttpMessageHandler
{
    private readonly object _lock = new();
    private readonly List<JsonObject> _products = new();
    private long _nextId = 1000;

    public ConcurrentQueue<HttpRequestMessage> Requests { get; } = new();
    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();

    /// <summary>Overrides the response for matching requests, before they are processed.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?> Intercept { get; set; } = _ => null;

    /// <summary>Overrides the response for matching requests, after they are processed.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?> InterceptAfter { get; set; } = _ => null;

    public void AddProduct(string? handle, long priceInCents, bool requireCreditCard = false, string? archivedAt = null) =>
        _products.Add(new JsonObject
        {
            ["id"] = _nextId++,
            ["name"] = $"{handle} name",
            ["handle"] = handle,
            ["price_in_cents"] = priceInCents,
            ["interval"] = 1,
            ["interval_unit"] = "month",
            ["require_credit_card"] = requireCreditCard,
            ["archived_at"] = archivedAt
        });

    public static HttpResponseMessage Status(HttpStatusCode status, string body = "") =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Enqueue(request);
        if (Intercept(request) is { } intercepted)
        {
            return intercepted;
        }

        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        await Task.Delay(20, cancellationToken);
        HttpResponseMessage response;
        lock (_lock)
        {
            response = Process(request, body);
        }
        return InterceptAfter(request) ?? response;
    }

    private HttpResponseMessage Process(HttpRequestMessage request, JsonNode? body)
    {
        var path = request.RequestUri!.AbsolutePath;
        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        switch (request.Method.Method, path)
        {
            case ("GET", "/site.json"):
                return Json(new JsonObject { ["site"] = new JsonObject { ["currency"] = "USD", ["relationship_invoicing_enabled"] = true } });
            case ("GET", "/product_families/handle:test-family/products.json"):
                var pageSize = int.Parse(query["per_page"]!);
                return Json(Wrap("product", _products.Skip((int.Parse(query["page"]!) - 1) * pageSize).Take(pageSize)));
            case ("GET", "/customers/lookup.json"):
                return Lookup("customer", Customers, query["reference"]!);
            case ("GET", "/subscriptions/lookup.json"):
                return Lookup("subscription", Subscriptions, query["reference"]!);
            case ("GET", _) when segments.Length == 3 && segments[0] == "customers" && segments[2] == "subscriptions.json":
                return Json(Wrap("subscription", Subscriptions.Where(s => s["customer"]!["id"]!.ToString() == segments[1])));
            case ("POST", "/customers.json"):
                return Create("customer", Customers, body!["customer"]!.DeepClone().AsObject());
            case ("POST", "/subscriptions.json"):
                var input = body!["subscription"]!;
                if (input["payment_collection_method"]?.GetValue<string>() != "remittance")
                {
                    return Status(HttpStatusCode.UnprocessableEntity, """{"errors":["No payment method was on file for the $29.00 balance"]}""");
                }
                var product = _products.Single(p => p["handle"]?.GetValue<string>() == input["product_handle"]!.GetValue<string>());
                return Create("subscription", Subscriptions, new JsonObject
                {
                    ["state"] = "active",
                    ["reference"] = input["reference"]!.GetValue<string>(),
                    ["currency"] = "USD",
                    ["product_price_in_cents"] = product["price_in_cents"]!.DeepClone(),
                    ["next_assessment_at"] = "2027-01-31T16:43:17+05:00",
                    ["current_period_ends_at"] = "2027-01-31T16:43:17+05:00",
                    ["cancel_at_end_of_period"] = false,
                    ["product"] = product.DeepClone(),
                    ["customer"] = new JsonObject { ["id"] = input["customer_id"]!.GetValue<long>() }
                });
            default:
                return Status(HttpStatusCode.NotFound);
        }
    }

    private HttpResponseMessage Create(string name, List<JsonObject> records, JsonObject record)
    {
        if (Find(records, record["reference"]!.GetValue<string>()) is not null)
        {
            return Status(HttpStatusCode.UnprocessableEntity, """{"errors":["Reference: must be unique - that value has been taken."]}""");
        }
        record["id"] = _nextId++;
        record["created_at"] = DateTimeOffset.UtcNow.ToString("O");
        records.Add(record);
        return Json(new JsonObject { [name] = record.DeepClone() }, HttpStatusCode.Created);
    }

    private static HttpResponseMessage Lookup(string name, List<JsonObject> records, string reference) =>
        Find(records, reference) is { } record ? Json(new JsonObject { [name] = record.DeepClone() }) : Status(HttpStatusCode.NotFound);

    private static JsonObject? Find(List<JsonObject> records, string reference) =>
        records.SingleOrDefault(r => string.Equals(r["reference"]!.GetValue<string>(), reference, StringComparison.OrdinalIgnoreCase));

    private static JsonArray Wrap(string name, IEnumerable<JsonObject> records) =>
        new(records.Select(r => (JsonNode)new JsonObject { [name] = r.DeepClone() }).ToArray());

    private static HttpResponseMessage Json(JsonNode node, HttpStatusCode status = HttpStatusCode.OK) =>
        Status(status, node.ToJsonString(new JsonSerializerOptions()));
}
