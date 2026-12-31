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
/// Stands in for Maxio below the SDK, at the HTTP transport. It deliberately does not reject duplicate
/// subscription references, so that tests prove the shop itself prevents duplicates.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _lock = new();
    private readonly List<JsonObject> _customers = new();
    private readonly List<JsonObject> _subscriptions = new();
    private int _nextId = 1000;

    public List<string> Requests { get; } = new();
    public List<JsonObject> SubscriptionWrites { get; } = new();
    public List<JsonObject> CustomerWrites { get; } = new();
    public string? LastAuthorization { get; private set; }

    public List<JsonObject> Products { get; } = new()
    {
        Product("pro", 29900),
        Product("basic", 2900),
        Product("card-only", 500, requireCreditCard: true),
        Product("retired", 100, archivedAt: "2024-01-01T00:00:00Z"),
        Product(null, 100)
    };

    /// <summary>Runs before a request is carried out: a non-null result, or an exception, replaces the answer.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Before { get; set; }

    /// <summary>Runs after a request was carried out, to lose its answer.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? After { get; set; }

    public bool RelationshipInvoicing { get; set; } = true;
    public TimeSpan WriteDelay { get; set; }

    public static JsonObject Product(string? handle, long price, bool requireCreditCard = false, string? archivedAt = null) => new()
    {
        ["id"] = 1,
        ["handle"] = handle,
        ["name"] = $"{handle} plan",
        ["price_in_cents"] = price,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["require_credit_card"] = requireCreditCard,
        ["archived_at"] = archivedAt
    };

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static bool IsSubscriptionWrite(HttpRequestMessage request) =>
        request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json");

    public static bool IsCustomerWrite(HttpRequestMessage request) =>
        request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/customers.json");

    public void SetSubscriptionState(int id, string state)
    {
        lock (_lock)
        {
            _subscriptions.Single(s => (int)s["id"]! == id)["state"] = state;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_lock)
        {
            Requests.Add($"{request.Method} {request.RequestUri}");
            LastAuthorization = request.Headers.Authorization?.ToString();
        }
        if (request.Method == HttpMethod.Post && WriteDelay > TimeSpan.Zero)
        {
            await Task.Delay(WriteDelay, cancellationToken);
        }

        var response = Before?.Invoke(request);
        if (response is null)
        {
            lock (_lock)
            {
                response = Handle(request, body);
            }
            response = After?.Invoke(request) ?? response;
        }
        response.RequestMessage = request;
        return response;
    }

    private HttpResponseMessage Handle(HttpRequestMessage request, string? body)
    {
        var path = request.RequestUri!.AbsolutePath;
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);

        if (IsCustomerWrite(request))
        {
            var customer = JsonNode.Parse(body!)!["customer"]!.AsObject();
            CustomerWrites.Add(customer.DeepClone().AsObject());
            if (_customers.Any(c => (string?)c["reference"] == (string?)customer["reference"]))
            {
                return Json(HttpStatusCode.UnprocessableEntity, """{"errors":["Reference: has already been taken"]}""");
            }
            customer["id"] = _nextId++;
            _customers.Add(customer);
            return Wrap("customer", customer, HttpStatusCode.Created);
        }
        if (IsSubscriptionWrite(request))
        {
            var sent = JsonNode.Parse(body!)!["subscription"]!.AsObject();
            SubscriptionWrites.Add(sent.DeepClone().AsObject());
            var product = Products.Single(p => (string?)p["handle"] == (string?)sent["product_handle"]);
            var subscription = new JsonObject
            {
                ["id"] = _nextId++,
                ["reference"] = (string?)sent["reference"],
                ["state"] = "active",
                ["currency"] = "USD",
                ["product_price_in_cents"] = (long)product["price_in_cents"]!,
                ["next_assessment_at"] = "2027-02-01T00:00:00Z",
                ["product"] = product.DeepClone(),
                ["customer"] = new JsonObject { ["id"] = (int)sent["customer_id"]! }
            };
            _subscriptions.Add(subscription);
            return Wrap("subscription", subscription, HttpStatusCode.Created);
        }
        if (path.EndsWith("/customers/lookup.json"))
        {
            return FindByReference(_customers, "customer", query["reference"]);
        }
        if (path.EndsWith("/subscriptions/lookup.json"))
        {
            return FindByReference(_subscriptions, "subscription", query["reference"]);
        }
        if (path.EndsWith("/subscriptions.json"))
        {
            var customerId = int.Parse(path.Split('/')[^2]);
            var items = _subscriptions.Where(s => (int)s["customer"]!["id"]! == customerId)
                .Select(s => (JsonNode)new JsonObject { ["subscription"] = s.DeepClone() });
            return Json(HttpStatusCode.OK, new JsonArray(items.ToArray()).ToJsonString());
        }
        if (path.EndsWith("/products.json"))
        {
            var perPage = int.Parse(query["per_page"]!);
            var items = Products.Skip((int.Parse(query["page"]!) - 1) * perPage).Take(perPage)
                .Select(p => (JsonNode)new JsonObject { ["product"] = p.DeepClone() });
            return Json(HttpStatusCode.OK, new JsonArray(items.ToArray()).ToJsonString());
        }
        if (path.EndsWith("/site.json"))
        {
            return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
            {
                site = new { currency = "USD", relationship_invoicing_enabled = RelationshipInvoicing }
            }));
        }
        return Json(HttpStatusCode.NotFound, "{}");
    }

    private static HttpResponseMessage FindByReference(List<JsonObject> records, string name, string? reference) =>
        records.FirstOrDefault(r => (string?)r["reference"] == reference) is { } found
            ? Wrap(name, found, HttpStatusCode.OK)
            : Json(HttpStatusCode.NotFound, "{}");

    private static HttpResponseMessage Wrap(string name, JsonObject record, HttpStatusCode status) =>
        Json(status, new JsonObject { [name] = record.DeepClone() }.ToJsonString());
}
