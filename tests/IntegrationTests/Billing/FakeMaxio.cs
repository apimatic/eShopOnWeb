#nullable enable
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

namespace Microsoft.eShopWeb.IntegrationTests.Billing;

/// <summary>
/// A stateful stand-in for the Maxio API behind the real SDK. Like Maxio, it refuses a second customer
/// with the same reference, but not a second subscription.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    private readonly object _lock = new();
    private int _nextId = 100;

    public List<JsonObject> Products { get; } = new() { Product("pro", 29900), Product("basic", 2900) };
    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();
    public bool RelationshipInvoicing { get; set; } = true;
    public ConcurrentQueue<(HttpMethod Method, Uri Uri, string Auth, string? Body)> Requests { get; } = new();

    /// <summary>Runs before the request is handled. Return a response, or throw, to answer instead of the fake.</summary>
    public Func<HttpRequestMessage, Task<HttpResponseMessage?>>? Before { get; set; }

    /// <summary>Runs after the request took effect. Return a response, or throw, to replace the real answer.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? After { get; set; }

    public int CustomerPosts => Requests.Count(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/customers.json"));
    public int SubscriptionPosts => Requests.Count(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/subscriptions.json"));

    public static bool IsSubscriptionPost(HttpRequestMessage r) => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json");
    public static bool IsCustomerPost(HttpRequestMessage r) => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/customers.json");
    public static bool IsSubscriptionLookup(HttpRequestMessage r) => r.RequestUri!.AbsolutePath.EndsWith("/subscriptions/lookup.json");

    public static JsonObject Product(string handle, long cents, bool requiresCard = false, bool archived = false) => new()
    {
        ["id"] = 1,
        ["handle"] = handle,
        ["name"] = $"{handle} plan",
        ["price_in_cents"] = cents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["require_credit_card"] = requiresCard,
        ["archived_at"] = archived ? "2024-01-01T00:00:00Z" : null
    };

    public static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) =>
        new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Enqueue((request.Method, request.RequestUri!, request.Headers.Authorization?.ToString() ?? "", body));

        var response = Before == null ? null : await Before(request);
        if (response == null)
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
        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);

        if (path.EndsWith("/products.json"))
        {
            var page = int.Parse(query["page"]!);
            var size = int.Parse(query["per_page"]!);
            return List("product", Products.Skip((page - 1) * size).Take(size));
        }

        if (path.EndsWith("/site.json"))
        {
            return One(HttpStatusCode.OK, "site", new JsonObject { ["currency"] = "USD", ["relationship_invoicing_enabled"] = RelationshipInvoicing });
        }

        if (IsCustomerPost(request))
        {
            var customer = JsonNode.Parse(body!)!["customer"]!.DeepClone().AsObject();
            if (Customers.Any(c => (string?)c["reference"] == (string?)customer["reference"]))
            {
                return Refusal("Reference: must be unique - that value has been taken.");
            }

            customer["id"] = _nextId++;
            Customers.Add(customer);
            return One(HttpStatusCode.Created, "customer", customer);
        }

        if (path.EndsWith("/customers/lookup.json"))
        {
            return Find(Customers, "customer", query["reference"]);
        }

        if (IsSubscriptionPost(request))
        {
            var sent = JsonNode.Parse(body!)!["subscription"]!;
            var subscription = AddSubscription((int)sent["customer_id"]!, (string)sent["product_handle"]!, (string?)sent["reference"], "active");
            return One(HttpStatusCode.Created, "subscription", subscription);
        }

        if (IsSubscriptionLookup(request))
        {
            return Find(Subscriptions, "subscription", query["reference"]);
        }

        var customerId = int.Parse(path.Split('/')[^2]);
        return List("subscription", Subscriptions.Where(s => (int)s["customer_id"]! == customerId));
    }

    public JsonObject AddSubscription(int customerId, string productHandle, string? reference, string state)
    {
        var product = Products.Single(p => (string?)p["handle"] == productHandle);
        var subscription = new JsonObject
        {
            ["id"] = _nextId++,
            ["customer_id"] = customerId,
            ["reference"] = reference,
            ["state"] = state,
            ["currency"] = "USD",
            ["product_price_in_cents"] = (long)product["price_in_cents"]!,
            ["next_assessment_at"] = "2027-01-31T00:00:00Z",
            ["created_at"] = "2026-12-31T00:00:00Z",
            ["product"] = product.DeepClone()
        };
        Subscriptions.Add(subscription);
        return subscription;
    }

    public static HttpResponseMessage Refusal(string error) =>
        Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray(error) });

    private static HttpResponseMessage One(HttpStatusCode status, string name, JsonObject item) =>
        Json(status, new JsonObject { [name] = item.DeepClone() });

    private static HttpResponseMessage List(string name, IEnumerable<JsonObject> items) =>
        Json(HttpStatusCode.OK, new JsonArray(items.Select(i => (JsonNode)new JsonObject { [name] = i.DeepClone() }).ToArray()));

    private static HttpResponseMessage Find(IEnumerable<JsonObject> items, string name, string? reference)
    {
        var item = items.FirstOrDefault(i => (string?)i["reference"] == reference);
        return item == null ? new HttpResponseMessage(HttpStatusCode.NotFound) : One(HttpStatusCode.OK, name, item);
    }
}
