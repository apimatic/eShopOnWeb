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
/// In-memory stand-in for the Maxio API, reproducing behavior observed on a real sandbox site:
/// references are unique, stay taken after cancellation, and are visible as "pending" during signup;
/// uniqueness tokens are spent on receipt; card-less signups must not use automatic collection.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    private readonly object _lock = new();
    private readonly HashSet<string> _spentTokens = new();
    private int _nextId = 1000;

    public ConcurrentQueue<HttpRequestMessage> Requests { get; } = new();
    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();
    public bool RelationshipInvoicing { get; set; } = true;

    /// <summary>Overrides the response to a request, before (false) or after (true) it has taken effect.</summary>
    public Func<HttpRequestMessage, bool, HttpResponseMessage?> Intercept { get; set; } = (_, _) => null;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Enqueue(request);
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken))!.AsObject();
        if (Intercept(request, false) is { } early)
        {
            return early;
        }

        var response = await HandleAsync(request, body);
        return Intercept(request, true) ?? response;
    }

    private async Task<HttpResponseMessage> HandleAsync(HttpRequestMessage request, JsonObject? body)
    {
        var path = request.RequestUri!.AbsolutePath;
        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
        var route = $"{request.Method} {(path.StartsWith("/maxio/") ? path["/maxio".Length..] : path)}";

        switch (route)
        {
            case "GET /site.json":
                return Json(HttpStatusCode.OK, new JsonObject
                {
                    ["site"] = new JsonObject { ["currency"] = "USD", ["relationship_invoicing_enabled"] = RelationshipInvoicing }
                });

            case "GET /product_families/handle:test-family/products.json":
                return Json(HttpStatusCode.OK, new JsonArray(Wrap("product", Product("gold")), Wrap("product", Product("silver")), Wrap("product", Product("card-only"))));

            case "GET /customers/lookup.json":
                return Lookup(Customers, "customer", query["reference"]);

            case "GET /subscriptions/lookup.json":
                return Lookup(Subscriptions, "subscription", query["reference"]);

            case "GET /subscriptions.json":
                lock (_lock)
                {
                    return Json(HttpStatusCode.OK, new JsonArray(Subscriptions
                        .Where(s => s["customer_id"]!.ToString() == query["customer_id"])
                        .Skip((int.Parse(query["page"]!) - 1) * int.Parse(query["per_page"]!))
                        .Take(int.Parse(query["per_page"]!))
                        .Select(s => (JsonNode)Wrap("subscription", s.DeepClone())).ToArray()));
                }

            case "POST /customers.json":
                lock (_lock)
                {
                    var customer = body!["customer"]!.DeepClone().AsObject();
                    if (IsTaken(Customers, customer))
                    {
                        return ReferenceTaken();
                    }

                    customer["id"] = _nextId++;
                    Customers.Add(customer);
                    return Json(HttpStatusCode.Created, Wrap("customer", customer.DeepClone()));
                }

            case "POST /subscriptions.json":
                JsonObject subscription;
                lock (_lock)
                {
                    if (!_spentTokens.Add(body!["uniqueness_token"]!.ToString()))
                    {
                        return Errors(HttpStatusCode.Conflict, "DuplicatePrevention::DuplicateSubmissionError");
                    }

                    subscription = body["subscription"]!.DeepClone().AsObject();
                    if (IsTaken(Subscriptions, subscription))
                    {
                        return ReferenceTaken();
                    }

                    if (subscription["payment_collection_method"]?.ToString() != (RelationshipInvoicing ? "remittance" : "invoice"))
                    {
                        return Errors(HttpStatusCode.UnprocessableEntity, "No payment method was on file for the $299.00 balance");
                    }

                    var product = Product(subscription["product_handle"]!.ToString());
                    subscription["id"] = _nextId++;
                    subscription["state"] = "pending";
                    subscription["product"] = product;
                    subscription["product_price_in_cents"] = product["price_in_cents"]!.DeepClone();
                    subscription["balance_in_cents"] = product["price_in_cents"]!.DeepClone();
                    subscription["currency"] = "USD";
                    subscription["created_at"] = "2026-12-31T16:25:30+05:00";
                    subscription["next_assessment_at"] = "2027-01-31T16:25:30+05:00";
                    subscription["current_period_ends_at"] = "2027-01-31T16:25:30+05:00";
                    Subscriptions.Add(subscription);
                }

                await Task.Delay(300);
                lock (_lock)
                {
                    subscription["state"] = "active";
                    return Json(HttpStatusCode.Created, Wrap("subscription", subscription.DeepClone()));
                }

            default:
                return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    public static HttpResponseMessage Errors(HttpStatusCode statusCode, params string[] errors) =>
        Json(statusCode, new JsonObject { ["errors"] = new JsonArray(errors.Select(e => (JsonNode)e).ToArray()) });

    private static HttpResponseMessage ReferenceTaken() =>
        Errors(HttpStatusCode.UnprocessableEntity, "Reference: must be unique - that value has been taken.");

    private static bool IsTaken(IEnumerable<JsonObject> existing, JsonObject candidate) =>
        existing.Any(e => e["reference"]!.ToString() == candidate["reference"]!.ToString());

    private HttpResponseMessage Lookup(List<JsonObject> resources, string name, string? reference)
    {
        lock (_lock)
        {
            var match = resources.SingleOrDefault(r => r["reference"]!.ToString() == reference);
            return match is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Json(HttpStatusCode.OK, Wrap(name, match.DeepClone()));
        }
    }

    private static JsonObject Product(string handle) => new()
    {
        ["name"] = $"The {handle} plan",
        ["handle"] = handle,
        ["price_in_cents"] = handle == "silver" ? 2950 : 29900,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["require_credit_card"] = handle == "card-only"
    };

    private static JsonObject Wrap(string name, JsonNode resource) => new() { [name] = resource };

    private static HttpResponseMessage Json(HttpStatusCode statusCode, JsonNode body) =>
        new(statusCode) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
}
