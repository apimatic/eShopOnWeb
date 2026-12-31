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
/// Stands in for Maxio below the SDK. It outlives the application under test, so a test can restart the application and
/// find the same customers and subscriptions.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    public const string FAMILY = "test-family";
    public const string LIST_PRODUCTS = "GET products";
    public const string READ_SITE = "GET site";
    public const string FIND_CUSTOMER = "GET customer";
    public const string CREATE_CUSTOMER = "POST customer";
    public const string LIST_SUBSCRIPTIONS = "GET subscriptions";
    public const string FIND_SUBSCRIPTION = "GET subscription";
    public const string CREATE_SUBSCRIPTION = "POST subscription";

    private readonly object _lock = new();
    private int _nextId = 1000;

    public List<JsonObject> Products { get; } = new()
    {
        Product(1, "pro", "Pro Plan", 29900),
        Product(2, "basic", "Basic Plan", 2950)
    };
    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();

    /// <summary>Replaces an operation's answer. The argument carries the operation out and returns its normal answer.</summary>
    public ConcurrentDictionary<string, Func<Func<HttpResponseMessage>, Task<HttpResponseMessage>>> Faults { get; } = new();

    public ConcurrentQueue<(string Operation, Uri Uri, string? Authorization, string? Body)> Requests { get; } = new();

    public int Count(string operation) => Requests.Count(r => r.Operation == operation);

    public JsonNode LastBody(string operation) => JsonNode.Parse(Requests.Last(r => r.Operation == operation).Body!)!;

    public static JsonObject Product(int id, string? handle, string name, long priceInCents) => new()
    {
        ["id"] = id,
        ["handle"] = handle,
        ["name"] = name,
        ["price_in_cents"] = priceInCents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["require_credit_card"] = false
    };

    public static HttpResponseMessage Json(HttpStatusCode status, JsonNode body)
        => new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Refusal(string message)
        => Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray(message) });

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var (operation, answer) = Route(request, body);
        Requests.Enqueue((operation, request.RequestUri!, request.Headers.Authorization?.ToString(), body));

        HttpResponseMessage LockedAnswer()
        {
            lock (_lock)
            {
                return answer();
            }
        }

        await Task.Delay(5, cancellationToken);
        var response = Faults.TryGetValue(operation, out var fault) ? await fault(LockedAnswer) : LockedAnswer();
        response.RequestMessage = request;
        return response;
    }

    private (string, Func<HttpResponseMessage>) Route(HttpRequestMessage request, string? body)
    {
        var path = request.RequestUri!.AbsolutePath;
        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
        var reference = query["reference"];
        var isPost = request.Method == HttpMethod.Post;

        if (path.EndsWith("/products.json"))
        {
            return (LIST_PRODUCTS, () => path == $"/product_families/handle%3A{FAMILY}/products.json"
                ? List(Products.Skip((int.Parse(query["page"]!) - 1) * int.Parse(query["per_page"]!)).Take(int.Parse(query["per_page"]!)), "product")
                : Json(HttpStatusCode.NotFound, "Not found"));
        }

        return path switch
        {
            "/site.json" => (READ_SITE, () => Json(HttpStatusCode.OK, new JsonObject
            {
                ["site"] = new JsonObject { ["currency"] = "EUR", ["relationship_invoicing_enabled"] = true }
            })),
            "/customers/lookup.json" => (FIND_CUSTOMER, () => Find(Customers, reference, "customer")),
            "/customers.json" when isPost => (CREATE_CUSTOMER, () => CreateCustomer(body!)),
            "/subscriptions/lookup.json" => (FIND_SUBSCRIPTION, () => Find(Subscriptions, reference, "subscription")),
            "/subscriptions.json" when isPost => (CREATE_SUBSCRIPTION, () => CreateSubscription(body!)),
            _ when path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json") => (LIST_SUBSCRIPTIONS, () =>
                List(Subscriptions.Where(s => (int)s["customer_id"]! == int.Parse(path.Split('/')[2])), "subscription")),
            _ => throw new InvalidOperationException($"Unexpected call to Maxio: {request.Method} {path}")
        };
    }

    private HttpResponseMessage CreateCustomer(string body)
    {
        var customer = JsonNode.Parse(body)!["customer"]!.DeepClone().AsObject();
        if (Customers.Any(c => (string?)c["reference"] == (string?)customer["reference"]))
        {
            return Refusal("Reference: must be unique - that value has been taken.");
        }

        customer["id"] = _nextId++;
        Customers.Add(customer);
        return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = customer.DeepClone() });
    }

    private HttpResponseMessage CreateSubscription(string body)
    {
        var sent = JsonNode.Parse(body)!["subscription"]!;
        var product = Products.Single(p => (string?)p["handle"] == (string?)sent["product_handle"]);
        var subscription = new JsonObject
        {
            ["id"] = _nextId++,
            ["state"] = "active",
            ["reference"] = (string?)sent["reference"],
            ["customer_id"] = (int)sent["customer_id"]!,
            ["product"] = product.DeepClone(),
            ["product_price_in_cents"] = (long)product["price_in_cents"]!,
            ["currency"] = "EUR",
            ["next_assessment_at"] = "2030-02-01T00:00:00Z",
            ["current_period_ends_at"] = "2030-02-01T00:00:00Z",
            ["created_at"] = "2030-01-01T00:00:00Z"
        };
        Subscriptions.Add(subscription);
        return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = subscription.DeepClone() });
    }

    private static HttpResponseMessage Find(IEnumerable<JsonObject> items, string? reference, string envelope)
        => items.FirstOrDefault(i => (string?)i["reference"] == reference) is { } item
            ? Json(HttpStatusCode.OK, new JsonObject { [envelope] = item.DeepClone() })
            : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") };

    private static HttpResponseMessage List(IEnumerable<JsonObject> items, string envelope)
        => Json(HttpStatusCode.OK, new JsonArray(items.Select(i => (JsonNode)new JsonObject { [envelope] = i.DeepClone() }).ToArray()));
}
