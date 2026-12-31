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
/// An in-memory stand-in for the Maxio API that behaves the way the real sandbox was seen to behave: references are
/// unique, and whoever loses a race for one is told so with a 422 or, at times, a 500.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    private readonly object _lock = new();
    private int _refusals;

    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();
    public bool IsDown { get; set; }

    private static readonly JsonObject[] Products =
    {
        Product("basic", 2900, false),
        Product("pro", 29900, false),
        Product("card-only", 999, true)
    };

    private static JsonObject Product(string handle, int price, bool requiresCard) => new()
    {
        ["handle"] = handle, ["name"] = $"The {handle} plan", ["price_in_cents"] = price, ["interval"] = 1,
        ["interval_unit"] = "month", ["require_credit_card"] = requiresCard
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));

        // Let concurrent requests interleave.
        await Task.Delay(5, cancellationToken);

        lock (_lock)
        {
            var (status, json) = IsDown ? (HttpStatusCode.ServiceUnavailable, null) : Handle(request, body);
            return new HttpResponseMessage(status) { Content = new StringContent(json?.ToJsonString() ?? "", Encoding.UTF8, "application/json") };
        }
    }

    private (HttpStatusCode, JsonNode?) Handle(HttpRequestMessage request, JsonNode? body)
    {
        var path = request.RequestUri!.AbsolutePath;
        var reference = HttpUtility.ParseQueryString(request.RequestUri.Query)["reference"];

        switch (request.Method.Method, path)
        {
            case ("GET", "/site.json"):
                return (HttpStatusCode.OK, JsonNode.Parse("""{"site":{"currency":"USD"}}"""));
            case ("GET", "/product_families/handle:test-family/products.json"):
                return (HttpStatusCode.OK, List("product", Products));
            case ("GET", "/customers/lookup.json"):
                return Lookup("customer", Customers, reference);
            case ("GET", "/subscriptions/lookup.json"):
                return Lookup("subscription", Subscriptions, reference);
            case ("POST", "/customers.json"):
                return Create("customer", Customers, body!["customer"]!.AsObject());
            case ("POST", "/subscriptions.json"):
                var subscription = body!["subscription"]!.AsObject();
                var product = Products.Single(p => (string?)p["handle"] == (string?)subscription["product_handle"]);
                subscription["product"] = product.DeepClone();
                subscription["product_price_in_cents"] = (int)product["price_in_cents"]!;
                subscription["state"] = "active";
                subscription["currency"] = "USD";
                subscription["next_assessment_at"] = "2030-02-01T00:00:00Z";
                return Create("subscription", Subscriptions, subscription);
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json"))
        {
            var customerId = int.Parse(path.Split('/')[2]);
            return (HttpStatusCode.OK, List("subscription", Subscriptions.Where(s => (int)s["customer_id"]! == customerId)));
        }

        return (HttpStatusCode.NotFound, null);
    }

    private (HttpStatusCode, JsonNode?) Create(string kind, List<JsonObject> records, JsonObject record)
    {
        if (records.Any(r => (string?)r["reference"] == (string?)record["reference"]))
        {
            return ++_refusals % 3 == 0
                ? (HttpStatusCode.InternalServerError, null)
                : (HttpStatusCode.UnprocessableEntity, JsonNode.Parse("""{"errors":["Reference: must be unique - that value has been taken."]}"""));
        }

        record["id"] = records.Count + 1;
        records.Add(record);
        return (HttpStatusCode.Created, Envelope(kind, record));
    }

    private static (HttpStatusCode, JsonNode?) Lookup(string kind, List<JsonObject> records, string? reference)
        => records.SingleOrDefault(r => (string?)r["reference"] == reference) is { } found
            ? (HttpStatusCode.OK, Envelope(kind, found))
            : (HttpStatusCode.NotFound, null);

    private static JsonArray List(string kind, IEnumerable<JsonObject> records)
        => new(records.Select(r => (JsonNode)Envelope(kind, r)).ToArray());

    private static JsonObject Envelope(string kind, JsonObject record) => new() { [kind] = record.DeepClone() };
}
