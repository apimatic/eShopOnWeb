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
/// In-memory stand-in for the Maxio operations the integration uses, with the behavior observed on a
/// sandbox site: references are unique, ignore case, and stay taken after cancellation.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    public const string ApiKey = "test-key";
    public const string BaseUrl = "https://maxio.test/prefix";
    public const string FamilyHandle = "test-family";

    private readonly object _lock = new();
    private long _nextId = 1000;

    public List<JsonObject> Products { get; } = new()
    {
        Product("gold", "Gold Plan", 29900),
        Product("silver", "Silver Plan", 2950),
        Product("card-only", "Card Plan", 500, requireCreditCard: true),
        Product(null, "No Handle", 100)
    };
    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();
    public List<string> Requests { get; } = new();

    /// <summary>Lets a test answer a request itself; called with "METHOD path" before normal handling.</summary>
    public Func<string, HttpResponseMessage?> Intercept { get; set; } = _ => null;

    /// <summary>Like <see cref="Intercept"/>, but called after the request took effect.</summary>
    public Func<string, HttpResponseMessage?> InterceptAfter { get; set; } = _ => null;

    public static HttpResponseMessage Respond(HttpStatusCode status, string body = "") =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        await Task.Yield(); // Let concurrent requests interleave as they would on a network

        lock (_lock)
        {
            var expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ApiKey}:x"));
            if (request.Headers.Authorization?.ToString() != expected)
            {
                return Respond(HttpStatusCode.Unauthorized, "HTTP Basic: Access denied.");
            }

            var url = request.RequestUri!;
            if (!url.AbsoluteUri.StartsWith(BaseUrl + "/"))
            {
                throw new HttpRequestException($"Unexpected address {url}");
            }

            var call = $"{request.Method} {url.AbsolutePath["/prefix/".Length..]}";
            Requests.Add(call);
            return Intercept(call) ?? HandleAndIntercept(call, HttpUtility.ParseQueryString(url.Query)["reference"], body);
        }
    }

    private HttpResponseMessage HandleAndIntercept(string call, string? reference, JsonNode? body)
    {
        var response = Handle(call, reference, body);
        return InterceptAfter(call) ?? response;
    }

    private HttpResponseMessage Handle(string call, string? reference, JsonNode? body)
    {
        switch (call)
        {
            case "GET site.json":
                return Ok(new JsonObject { ["site"] = new JsonObject { ["currency"] = "EUR" } });
            case $"GET product_families/handle:{FamilyHandle}/products.json":
                return OkList("product", Products);
            case "GET customers/lookup.json":
                return OkOrNotFound("customer", Find(Customers, reference));
            case "GET subscriptions/lookup.json":
                return OkOrNotFound("subscription", Find(Subscriptions, reference));
            case "POST customers.json":
                return Create("customer", Customers, (JsonObject)body!["customer"]!.DeepClone());
            case "POST subscriptions.json":
                var subscription = (JsonObject)body!["subscription"]!.DeepClone();
                var product = Products.Single(p => (string?)p["handle"] == (string?)subscription["product_handle"]);
                subscription["state"] = "active";
                subscription["currency"] = "EUR";
                subscription["product_price_in_cents"] = (long)product["price_in_cents"]!;
                subscription["next_assessment_at"] = "2030-02-01T10:00:00+05:00";
                subscription["current_period_ends_at"] = "2030-02-01T10:00:00+05:00";
                subscription["created_at"] = $"2030-01-01T10:00:{Subscriptions.Count:00}+05:00";
                subscription["product"] = product.DeepClone();
                return Create("subscription", Subscriptions, subscription);
        }

        var byId = Subscriptions.SingleOrDefault(s => call == $"GET subscriptions/{s["id"]}.json");
        if (byId is not null)
        {
            return Ok(new JsonObject { ["subscription"] = byId.DeepClone() });
        }

        var customerId = call.Split('/').ElementAtOrDefault(1);
        return call == $"GET customers/{customerId}/subscriptions.json"
            ? OkList("subscription", Subscriptions.Where(s => s["customer_id"]!.ToString() == customerId))
            : Respond(HttpStatusCode.NotFound);
    }

    private HttpResponseMessage Create(string name, List<JsonObject> records, JsonObject record)
    {
        if (Find(records, (string?)record["reference"]) is not null)
        {
            return Respond(HttpStatusCode.UnprocessableEntity, """{"errors":["Reference: must be unique - that value has been taken."]}""");
        }

        record["id"] = _nextId++;
        records.Add(record);
        return Respond(HttpStatusCode.Created, new JsonObject { [name] = record.DeepClone() }.ToJsonString());
    }

    private static JsonObject? Find(IEnumerable<JsonObject> records, string? reference) =>
        records.SingleOrDefault(r => string.Equals((string?)r["reference"], reference, StringComparison.OrdinalIgnoreCase));

    private static HttpResponseMessage Ok(JsonNode body) => Respond(HttpStatusCode.OK, body.ToJsonString());

    private static HttpResponseMessage OkOrNotFound(string name, JsonObject? record) =>
        record is null ? Respond(HttpStatusCode.NotFound) : Ok(new JsonObject { [name] = record.DeepClone() });

    private static HttpResponseMessage OkList(string name, IEnumerable<JsonObject> records) =>
        Ok(new JsonArray(records.Select(r => (JsonNode)new JsonObject { [name] = r.DeepClone() }).ToArray()));

    private static JsonObject Product(string? handle, string name, long cents, bool requireCreditCard = false) => new()
    {
        ["id"] = cents,
        ["handle"] = handle,
        ["name"] = name,
        ["description"] = null,
        ["price_in_cents"] = cents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["require_credit_card"] = requireCreditCard,
        ["archived_at"] = null
    };
}
