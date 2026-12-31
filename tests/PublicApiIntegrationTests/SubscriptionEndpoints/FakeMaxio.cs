using System;
using System.Collections.Concurrent;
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
/// In-memory Maxio behaving like the sandbox: references are unique, and a subscription takes a moment to be
/// created, during which it is "pending" while competing requests are already being refused.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    private readonly object _lock = new();
    private int _nextId = 100;

    public List<JsonNode> Customers { get; } = new();
    public List<JsonNode> Subscriptions { get; } = new();
    public ConcurrentQueue<HttpRequestMessage> Requests { get; } = new();

    /// <summary>Answers a request instead of the default behaviour when it returns a response.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?> Intercept { get; set; } = _ => null;

    public JsonNode[] Products { get; set; } = { Product("pro", 29900), Product("basic", 2950), Product("card-only", 100, true), Product(null, 5) };

    public static JsonNode Product(string? handle, long cents, bool requireCard = false) => new JsonObject
    {
        ["product"] = new JsonObject
        {
            ["id"] = 1,
            ["name"] = $"{handle} plan",
            ["handle"] = handle,
            ["description"] = null,
            ["price_in_cents"] = cents,
            ["interval"] = 1,
            ["interval_unit"] = "month",
            ["require_credit_card"] = requireCard,
            ["initial_charge_in_cents"] = null,
            ["trial_interval"] = null,
            ["archived_at"] = null
        }
    };

    public static HttpResponseMessage Json(HttpStatusCode status, string body)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Enqueue(request);
        if (Intercept(request) is { } intercepted)
        {
            return intercepted;
        }

        var path = request.RequestUri!.AbsolutePath;
        var reference = HttpUtility.ParseQueryString(request.RequestUri.Query)["reference"];
        var body = request.Content == null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));

        JsonNode? created = null;
        lock (_lock)
        {
            switch (request.Method.Method, path)
            {
                case ("GET", "/prefix/site.json"):
                    return Json(HttpStatusCode.OK, """{"site":{"currency":"EUR","relationship_invoicing_enabled":true}}""");
                case ("GET", "/prefix/product_families/handle:my-family/products.json"):
                    return Json(HttpStatusCode.OK, new JsonArray(Products.Select(p => p.DeepClone()).ToArray()).ToJsonString());
                case ("GET", "/prefix/customers/lookup.json"):
                    return Lookup(Customers, "customer", reference);
                case ("GET", "/prefix/subscriptions/lookup.json"):
                    return Lookup(Subscriptions, "subscription", reference);
                case ("GET", _) when path.StartsWith("/prefix/customers/") && path.EndsWith("/subscriptions.json"):
                    return Json(HttpStatusCode.OK, new JsonArray(Subscriptions.Select(s => s.DeepClone()).ToArray()).ToJsonString());
                case ("POST", "/prefix/customers.json"):
                    if (IsTaken(Customers, "customer", body!["customer"]!["reference"]))
                    {
                        return ReferenceTaken();
                    }

                    body["customer"]!["id"] = _nextId++;
                    Customers.Add(body);
                    return Json(HttpStatusCode.Created, body.ToJsonString());
                case ("POST", "/prefix/subscriptions.json"):
                    var subscription = body!["subscription"]!;
                    if (IsTaken(Subscriptions, "subscription", subscription["reference"]))
                    {
                        return ReferenceTaken();
                    }

                    if ((string?)subscription["payment_collection_method"] != "remittance")
                    {
                        return Json(HttpStatusCode.UnprocessableEntity, """{"errors":["No payment method was on file for the balance"]}""");
                    }

                    var product = Products.Single(p => (string?)p["product"]!["handle"] == (string?)subscription["product_handle"])["product"]!;
                    subscription["id"] = _nextId++;
                    subscription["state"] = "pending";
                    subscription["currency"] = "EUR";
                    subscription["product"] = product.DeepClone();
                    subscription["product_price_in_cents"] = (long)product["price_in_cents"]!;
                    Subscriptions.Add(body);
                    created = body;
                    break;
                default:
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        await Task.Delay(200, cancellationToken);
        lock (_lock)
        {
            created["subscription"]!["state"] = "active";
            created["subscription"]!["next_assessment_at"] = "2030-01-31T14:12:00+05:00";
            return Json(HttpStatusCode.Created, created.ToJsonString());
        }
    }

    private static bool IsTaken(List<JsonNode> items, string kind, JsonNode? reference)
        => items.Any(i => (string?)i[kind]!["reference"] == (string?)reference);

    private static HttpResponseMessage Lookup(List<JsonNode> items, string kind, string? reference)
        => items.FirstOrDefault(i => (string?)i[kind]!["reference"] == reference) is { } found
            ? Json(HttpStatusCode.OK, found.ToJsonString())
            : new HttpResponseMessage(HttpStatusCode.NotFound);

    private static HttpResponseMessage ReferenceTaken()
        => Json(HttpStatusCode.UnprocessableEntity, """{"errors":["Reference: must be unique - that value has been taken."]}""");
}
