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
/// In-memory stand-in for the Maxio API. Response shapes, status codes and the unique "reference" rule match what the
/// real sandbox returns.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    public const string BaseUrl = "https://maxio.test/prefix";
    public const string ApiKey = "test-key";
    public const string Family = "test-family";

    private readonly object _lock = new();
    private long _nextId = 1000;

    public List<JsonObject> Products { get; } = new()
    {
        Product(1, "gold", 9900),
        Product(2, "silver", 1950),
        Product(3, "card-only", 500, requireCreditCard: true),
        Product(4, "retired", 100, archivedAt: "2026-01-01T00:00:00Z"),
        Product(5, null, 100)
    };
    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();
    public List<HttpRequestMessage> Requests { get; } = new();

    /// <summary>
    /// Returns a status to fail the request with, or null to handle it normally.
    /// </summary>
    public Func<HttpRequestMessage, HttpStatusCode?> Fail { get; set; } = _ => null;

    /// <summary>
    /// Stores the next subscription but answers 504, like a gateway timeout after the write went through.
    /// </summary>
    public bool LoseNextSubscriptionResponse { get; set; }

    /// <summary>
    /// Number of upcoming reads that see subscriptions as still being created.
    /// </summary>
    public int PendingReads { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        await Task.Delay(20, cancellationToken); // lets concurrent callers interleave

        lock (_lock)
        {
            Requests.Add(request);
            return Fail(request) is { } status ? Json(status, new { errors = new[] { "secret provider detail" } }) : Handle(request, body);
        }
    }

    private HttpResponseMessage Handle(HttpRequestMessage request, JsonNode? body)
    {
        var path = request.RequestUri!.AbsolutePath;
        var reference = HttpUtility.ParseQueryString(request.RequestUri.Query)["reference"];

        switch ($"{request.Method} {path}")
        {
            case $"GET /prefix/product_families/handle:{Family}/products.json":
                return Json(HttpStatusCode.OK, Products.Select(p => new { product = p }));
            case "GET /prefix/customers/lookup.json":
                return Find(Customers, "customer", reference);
            case "GET /prefix/subscriptions/lookup.json":
                return Find(Subscriptions.Select(AsRead), "subscription", reference);
            case "POST /prefix/customers.json":
                return Create(Customers, "customer", body!["customer"]!.DeepClone().AsObject());
            case "POST /prefix/subscriptions.json":
                return CreateSubscription(body!["subscription"]!.AsObject());
        }

        if (path.StartsWith("/prefix/customers/") && path.EndsWith("/subscriptions.json"))
        {
            var customerId = long.Parse(path.Split('/')[3]);
            return Json(HttpStatusCode.OK, Subscriptions
                .Where(s => (long)s["customer_id"]! == customerId)
                .Select(s => new { subscription = AsRead(s) }));
        }

        if (path.StartsWith("/prefix/subscriptions/") && request.Method == HttpMethod.Get)
        {
            var id = long.Parse(path.Split('/', '.')[3]);
            return Json(HttpStatusCode.OK, new { subscription = AsRead(Subscriptions.Single(s => (long)s["id"]! == id)) });
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private JsonObject AsRead(JsonObject subscription)
    {
        if (PendingReads == 0)
        {
            return subscription;
        }

        PendingReads--;
        var pending = subscription.DeepClone().AsObject();
        pending["state"] = "pending";
        pending["next_assessment_at"] = null;
        return pending;
    }

    private HttpResponseMessage CreateSubscription(JsonObject input)
    {
        if ((string?)input["payment_collection_method"] != "remittance")
        {
            return Json(HttpStatusCode.UnprocessableEntity, new { errors = new[] { "No payment method was on file" } });
        }

        var product = Products.Single(p => (string?)p["handle"] == (string)input["product_handle"]!);
        var response = Create(Subscriptions, "subscription", new JsonObject
        {
            ["reference"] = (string?)input["reference"],
            ["customer_id"] = (long)input["customer_id"]!,
            ["state"] = "active",
            ["product_price_in_cents"] = (long)product["price_in_cents"]!,
            ["currency"] = "USD",
            ["cancel_at_end_of_period"] = false,
            ["next_assessment_at"] = "2027-01-31T15:45:23+05:00",
            ["created_at"] = "2026-12-31T15:45:23+05:00",
            ["product"] = product.DeepClone()
        });

        if (LoseNextSubscriptionResponse)
        {
            LoseNextSubscriptionResponse = false;
            return new HttpResponseMessage(HttpStatusCode.GatewayTimeout);
        }

        return response;
    }

    private HttpResponseMessage Create(List<JsonObject> records, string root, JsonObject record)
    {
        if (records.Any(r => (string?)r["reference"] == (string?)record["reference"]))
        {
            return Json(HttpStatusCode.UnprocessableEntity,
                new { errors = new[] { "Reference: must be unique - that value has been taken." } });
        }

        record["id"] = _nextId++;
        records.Add(record);
        return Json(HttpStatusCode.Created, new Dictionary<string, object> { [root] = record });
    }

    private static HttpResponseMessage Find(IEnumerable<JsonObject> records, string root, string? reference)
    {
        var record = records.SingleOrDefault(r => (string?)r["reference"] == reference);
        return record is null
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : Json(HttpStatusCode.OK, new Dictionary<string, object> { [root] = record });
    }

    private static HttpResponseMessage Json(HttpStatusCode status, object body) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
    };

    private static JsonObject Product(long id, string? handle, long cents, bool requireCreditCard = false, string? archivedAt = null) => new()
    {
        ["id"] = id,
        ["name"] = $"{handle} plan",
        ["handle"] = handle,
        ["price_in_cents"] = cents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["require_credit_card"] = requireCreditCard,
        ["archived_at"] = archivedAt
    };
}
