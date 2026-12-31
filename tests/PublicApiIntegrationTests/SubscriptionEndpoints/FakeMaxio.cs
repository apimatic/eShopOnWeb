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
/// In-memory stand-in for the Maxio API, reproducing the behavior the integration depends on:
/// unique references, 404 on failed lookups, and no "automatic" signup without a card.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    private readonly object _sync = new();
    private int _nextId = 100;

    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();
    public List<HttpRequestMessage> Requests { get; } = new();

    /// <summary>Returning a response from here bypasses the normal behavior.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?> Intercept { get; set; } = _ => null;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        await Task.Yield();
        lock (_sync)
        {
            Requests.Add(request);
            return Intercept(request) ?? Respond(request, body);
        }
    }

    private HttpResponseMessage Respond(HttpRequestMessage request, JsonNode? body)
    {
        var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
        var path = Uri.UnescapeDataString(request.RequestUri.AbsolutePath).Replace("/base/", "/");
        switch (request.Method.Method, path)
        {
            case ("GET", "/site.json"):
                return Json(HttpStatusCode.OK, """{"site":{"currency":"EUR"}}""");
            case ("GET", "/product_families/handle:test-family/products.json"):
                // two pages, to prove that paging works
                var products = Enumerable.Range(0, 199).Select(i => Product($"filler-{i}", 100_000)).Prepend(Product("silver", 2950));
                var page = query["page"] == "1" ? products : new[] { Product("gold", 9900) };
                return Json(HttpStatusCode.OK, $"[{string.Join(",", page.Select(p => $$"""{"product":{{p}}}"""))}]");
            case ("GET", "/customers/lookup.json"):
                return Lookup("customer", Customers, query["reference"]);
            case ("GET", "/subscriptions/lookup.json"):
                return Lookup("subscription", Subscriptions, query["reference"]);
            case ("POST", "/customers.json"):
                return Create("customer", Customers, body!["customer"]!.AsObject());
            case ("POST", "/subscriptions.json"):
                var subscription = body!["subscription"]!.AsObject();
                if ((string?)subscription["payment_collection_method"] != "remittance")
                    return Json(HttpStatusCode.UnprocessableEntity, """{"errors":["No payment method was on file"]}""");
                subscription["state"] = "active";
                subscription["currency"] = "EUR";
                subscription["product_price_in_cents"] = 2950;
                subscription["created_at"] = "2026-01-31T10:00:00+05:00";
                subscription["next_assessment_at"] = "2026-02-28T10:00:00+05:00";
                subscription["product"] = JsonNode.Parse(Product((string)subscription["product_handle"]!, 2950));
                return Create("subscription", Subscriptions, subscription);
            default:
                var customerId = path.Split('/')[2];
                var owned = Subscriptions.Where(s => s["customer_id"]!.ToString() == customerId);
                return Json(HttpStatusCode.OK, $"[{string.Join(",", owned.Select(s => $$"""{"subscription":{{s.ToJsonString()}}}"""))}]");
        }
    }

    private static string Product(string handle, int cents) =>
        $$"""{"handle":"{{handle}}","name":"{{handle}} plan","description":null,"price_in_cents":{{cents}},"interval":1,"interval_unit":"month","require_credit_card":false}""";

    private HttpResponseMessage Create(string name, List<JsonObject> store, JsonObject item)
    {
        if (store.Any(i => (string?)i["reference"] == (string?)item["reference"]))
            return Json(HttpStatusCode.UnprocessableEntity, """{"errors":["Reference: must be unique - that value has been taken."]}""");
        item["id"] = _nextId++;
        store.Add(item);
        return Json(HttpStatusCode.Created, $$"""{"{{name}}":{{item.ToJsonString()}}}""");
    }

    private static HttpResponseMessage Lookup(string name, List<JsonObject> store, string? reference)
    {
        var item = store.SingleOrDefault(i => (string?)i["reference"] == reference);
        return item is null
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : Json(HttpStatusCode.OK, $$"""{"{{name}}":{{item.ToJsonString()}}}""");
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
