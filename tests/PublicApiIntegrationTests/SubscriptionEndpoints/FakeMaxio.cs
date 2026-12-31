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
/// Stands in for Maxio below the SDK, so tests exercise the real SDK: its URLs, JSON, retries and errors.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly List<JsonObject> _customers = new();
    private readonly List<JsonObject> _subscriptions = new();
    private int _nextId = 1000;

    /// <summary>Method, path and body of every request, in order.</summary>
    public ConcurrentQueue<(HttpMethod Method, Uri Uri, string Body)> Requests { get; } = new();

    /// <summary>Runs before a request is handled. Returning a response, or throwing, replaces the handling.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?> Before { get; set; } = _ => null;

    /// <summary>Runs after a request took effect. Throwing loses the response, as a dropped connection does.</summary>
    public Action<HttpRequestMessage> After { get; set; } = _ => { };

    public bool RelationshipInvoicing { get; set; } = true;

    public int CountPosts(string path) => Requests.Count(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith(path));

    public JsonNode LastPost(string path) =>
        JsonNode.Parse(Requests.Last(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith(path)).Body)!;

    public void SetState(string state)
    {
        lock (_gate)
        {
            _subscriptions.ForEach(s => s["state"] = state);
        }
    }

    public static bool IsPost(HttpRequestMessage request, string path) =>
        request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith(path);

    public static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Enqueue((request.Method, request.RequestUri!, body));

        // Gives concurrent requests the chance to overlap.
        await Task.Delay(20, cancellationToken);

        var response = Before(request) ?? Handle(request, body);
        After(request);
        response.RequestMessage = request;
        return response;
    }

    private HttpResponseMessage Handle(HttpRequestMessage request, string body)
    {
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        var reference = HttpUtility.ParseQueryString(request.RequestUri.Query)["reference"];

        lock (_gate)
        {
            if (request.Method == HttpMethod.Post)
            {
                return path switch
                {
                    "/customers.json" => CreateCustomer(JsonNode.Parse(body)!["customer"]!),
                    "/subscriptions.json" => CreateSubscription(JsonNode.Parse(body)!["subscription"]!),
                    _ => Json(HttpStatusCode.NotFound, "")
                };
            }

            return path switch
            {
                "/product_families/handle:test-family/products.json" => Ok(new JsonArray(
                    Wrap("product", Product("gold", "Gold Plan", 29900)),
                    Wrap("product", Product("silver", "Silver Plan", 2950)),
                    Wrap("product", Product("retired", "Retired Plan", 100, archived: true)))),
                "/site.json" => Ok(Wrap("site", new JsonObject
                {
                    ["currency"] = "EUR",
                    ["relationship_invoicing_enabled"] = RelationshipInvoicing
                })),
                "/customers/lookup.json" => Find("customer", _customers, reference),
                "/subscriptions/lookup.json" => Find("subscription", _subscriptions, reference),
                _ when path.StartsWith("/customers/") => Ok(new JsonArray(_subscriptions
                    .Where(s => path == $"/customers/{s["customer_id"]}/subscriptions.json")
                    .Select(s => (JsonNode)Wrap("subscription", s)).ToArray())),
                _ => Json(HttpStatusCode.NotFound, "")
            };
        }
    }

    private HttpResponseMessage CreateCustomer(JsonNode input)
    {
        if (_customers.Any(c => Same(c, input)))
        {
            return Json(HttpStatusCode.UnprocessableEntity, """{"errors":["Reference: must be unique - that value has been taken."]}""");
        }

        var customer = new JsonObject { ["id"] = _nextId++, ["reference"] = input["reference"]!.GetValue<string>() };
        _customers.Add(customer);
        return Json(HttpStatusCode.Created, Wrap("customer", customer).ToJsonString());
    }

    private HttpResponseMessage CreateSubscription(JsonNode input)
    {
        if (_subscriptions.Any(s => Same(s, input)))
        {
            return Json(HttpStatusCode.UnprocessableEntity, """{"errors":["Reference: must be unique."]}""");
        }

        var handle = input["product_handle"]!.GetValue<string>();
        var subscription = new JsonObject
        {
            ["id"] = _nextId++,
            ["customer_id"] = input["customer_id"]!.GetValue<int>(),
            ["reference"] = input["reference"]!.GetValue<string>(),
            ["state"] = "active",
            ["currency"] = "EUR",
            ["product_price_in_cents"] = 29900,
            ["next_assessment_at"] = "2030-02-01T00:00:00Z",
            ["created_at"] = "2030-01-01T00:00:00Z",
            ["product"] = Product(handle, "Gold Plan", 29900)
        };
        _subscriptions.Add(subscription);
        return Json(HttpStatusCode.Created, Wrap("subscription", subscription).ToJsonString());
    }

    private static bool Same(JsonNode a, JsonNode b) => a["reference"]!.GetValue<string>() == b["reference"]!.GetValue<string>();

    private static HttpResponseMessage Find(string name, List<JsonObject> records, string? reference)
    {
        var match = records.FirstOrDefault(r => r["reference"]!.GetValue<string>() == reference);
        return match is null ? Json(HttpStatusCode.NotFound, "") : Ok(Wrap(name, match));
    }

    private static JsonObject Product(string handle, string name, int cents, bool archived = false) => new()
    {
        ["handle"] = handle,
        ["name"] = name,
        ["price_in_cents"] = cents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["archived_at"] = archived ? "2020-01-01T00:00:00Z" : null
    };

    private static JsonObject Wrap(string name, JsonObject value) => new() { [name] = value.DeepClone() };

    private static HttpResponseMessage Ok(JsonNode body) => Json(HttpStatusCode.OK, body.ToJsonString());
}
