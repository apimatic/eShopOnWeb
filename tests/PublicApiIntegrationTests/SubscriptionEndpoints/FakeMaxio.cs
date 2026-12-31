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
/// An in-memory Maxio that sits below the real SDK client, so tests cover the wire format as well. Unlike the
/// real one it deliberately accepts duplicate references: preventing those is our job.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _lock = new();
    private int _nextId = 100;

    public List<(HttpMethod Method, Uri Uri, string? Body)> Requests { get; } = new();
    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();
    public List<JsonObject> Products { get; } = new()
    {
        Product("pro", "Pro Plan", 29900),
        Product("basic", "Basic Plan", 2900)
    };

    /// <summary>Runs before a request is handled; a non-null result is the answer.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?> Before { get; set; } = _ => null;

    /// <summary>Runs after a request took effect; may throw to lose the response.</summary>
    public Action<HttpRequestMessage> After { get; set; } = _ => { };

    public TimeSpan WriteLatency { get; set; } = TimeSpan.Zero;

    public int CustomerPosts => Count("/customers.json");
    public int SubscriptionPosts => Count("/subscriptions.json");

    public static JsonObject Product(string handle, string name, long cents) => new()
    {
        ["id"] = Math.Abs(handle.GetHashCode()),
        ["handle"] = handle,
        ["name"] = name,
        ["price_in_cents"] = cents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["require_credit_card"] = false
    };

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_lock)
        {
            Requests.Add((request.Method, request.RequestUri!, body));
        }

        var response = Before(request);
        if (response is null)
        {
            if (request.Method == HttpMethod.Post && WriteLatency > TimeSpan.Zero)
            {
                await Task.Delay(WriteLatency, cancellationToken);
            }
            lock (_lock)
            {
                response = Handle(request, body);
            }
            After(request);
        }
        response.RequestMessage = request;
        return response;
    }

    private HttpResponseMessage Handle(HttpRequestMessage request, string? body)
    {
        var path = request.RequestUri!.AbsolutePath;
        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
        path = path.StartsWith("/prefix") ? path["/prefix".Length..] : path;

        if (request.Method == HttpMethod.Post)
        {
            var sent = JsonNode.Parse(body!)!.AsObject();
            if (path == "/customers.json")
            {
                var customer = sent["customer"]!.DeepClone().AsObject();
                customer["id"] = ++_nextId;
                Customers.Add(customer);
                return Envelope("customer", customer, HttpStatusCode.Created);
            }

            var wanted = sent["subscription"]!;
            var subscription = new JsonObject
            {
                ["id"] = ++_nextId,
                ["reference"] = wanted["reference"]?.GetValue<string>(),
                ["state"] = "active",
                ["customer_id"] = wanted["customer_id"]!.GetValue<int>(),
                ["currency"] = "USD",
                ["next_assessment_at"] = "2027-01-31T10:00:00-05:00",
                ["product"] = Products.Single(p => (string?)p["handle"] == (string?)wanted["product_handle"]).DeepClone()
            };
            subscription["product_price_in_cents"] = subscription["product"]!["price_in_cents"]!.GetValue<long>();
            Subscriptions.Add(subscription);
            return Envelope("subscription", subscription, HttpStatusCode.Created);
        }

        if (Uri.UnescapeDataString(path) == "/product_families/handle:test-family/products.json")
        {
            var size = int.Parse(query["per_page"]!);
            return List("product", Products.Skip((int.Parse(query["page"]!) - 1) * size).Take(size));
        }
        if (path == "/customers/lookup.json")
        {
            return One("customer", Customers.FirstOrDefault(c => (string?)c["reference"] == query["reference"]));
        }
        if (path == "/subscriptions/lookup.json")
        {
            return One("subscription", Subscriptions.FirstOrDefault(s => (string?)s["reference"] == query["reference"]));
        }
        if (path.StartsWith("/customers/"))
        {
            var id = int.Parse(path.Split('/')[2]);
            return List("subscription", Subscriptions.Where(s => (int?)s["customer_id"] == id));
        }
        if (path.StartsWith("/subscriptions/"))
        {
            var id = int.Parse(path.Split('/')[2].Replace(".json", ""));
            return One("subscription", Subscriptions.FirstOrDefault(s => (int?)s["id"] == id));
        }
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private int Count(string pathEnd)
    {
        lock (_lock)
        {
            return Requests.Count(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith(pathEnd));
        }
    }

    private static HttpResponseMessage One(string name, JsonObject? item) =>
        item is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Envelope(name, item, HttpStatusCode.OK);

    private static HttpResponseMessage Envelope(string name, JsonObject item, HttpStatusCode status) =>
        Json(status, new JsonObject { [name] = item.DeepClone() }.ToJsonString());

    private static HttpResponseMessage List(string name, IEnumerable<JsonObject> items) =>
        Json(HttpStatusCode.OK, new JsonArray(items.Select(i => (JsonNode)new JsonObject { [name] = i.DeepClone() }).ToArray()).ToJsonString());
}
