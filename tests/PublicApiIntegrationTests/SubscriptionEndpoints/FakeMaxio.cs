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

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Stands in for Maxio below the SDK. It deliberately accepts duplicate references, so a duplicate write is visible.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly List<JsonObject> _customers = new();
    private readonly List<JsonObject> _subscriptions = new();
    private int _nextId = 1000;

    public record Call(string Method, string Path, string Query, string? Body, string? Authorization, Uri Uri);

    public ConcurrentQueue<Call> Calls { get; } = new();

    public List<JsonObject> Products { get; } = new()
    {
        Product("plan-pro", "Pro", 29900),
        Product("plan-basic", "Basic", 2900)
    };

    public bool RelationshipInvoicing { get; set; } = true;

    /// <summary>Answers instead of the fake when it returns something. Receives "METHOD path".</summary>
    public Func<string, HttpResponseMessage?> Intercept { get; set; } = _ => null;

    /// <summary>Runs after a write was applied and before it is answered; throw to lose the answer.</summary>
    public Action<string> AfterWrite { get; set; } = _ => { };

    public int Count(string method, string path) => Calls.Count(c => c.Method == method && c.Path == path);

    public static JsonObject Product(string handle, string name, long cents) => new()
    {
        ["id"] = handle.GetHashCode() & 0xffff,
        ["handle"] = handle,
        ["name"] = name,
        ["price_in_cents"] = cents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["require_credit_card"] = false
    };

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public void SetAllStates(string state)
    {
        lock (_gate)
        {
            _subscriptions.ForEach(s => s["state"] = state);
        }
    }

    public void RemoveSubscriptions()
    {
        lock (_gate)
        {
            _subscriptions.Clear();
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath).Replace("/base/", "/");
        Calls.Enqueue(new Call(request.Method.Method, path, request.RequestUri.Query, body, request.Headers.Authorization?.ToString(), request.RequestUri));

        // Long enough for concurrent requests to overlap.
        await Task.Delay(20, cancellationToken);

        var operation = $"{request.Method} {path}";
        var response = Intercept(operation) ?? Answer(operation, request.RequestUri, body);
        if (request.Method == HttpMethod.Post)
        {
            AfterWrite(operation);
        }
        response.RequestMessage = request;
        return response;
    }

    private HttpResponseMessage Answer(string operation, Uri uri, string? body)
    {
        lock (_gate)
        {
            var reference = System.Web.HttpUtility.ParseQueryString(uri.Query)["reference"];
            switch (operation)
            {
                case "GET /site.json":
                    return Ok(new JsonObject { ["site"] = new JsonObject { ["currency"] = "USD", ["relationship_invoicing_enabled"] = RelationshipInvoicing } });

                case "GET /product_families/handle:test-family/products.json":
                    return Ok(new JsonArray(Products.Select(p => (JsonNode)new JsonObject { ["product"] = p.DeepClone() }).ToArray()));

                case "GET /customers/lookup.json":
                    return Found("customer", _customers.FirstOrDefault(c => (string?)c["reference"] == reference));

                case "GET /subscriptions/lookup.json":
                    return Found("subscription", _subscriptions.FirstOrDefault(s => (string?)s["reference"] == reference));

                case "POST /customers.json":
                    var customer = (JsonObject)JsonNode.Parse(body!)!["customer"]!.DeepClone();
                    customer["id"] = _nextId++;
                    _customers.Add(customer);
                    return Created("customer", customer);

                case "POST /subscriptions.json":
                    var sent = JsonNode.Parse(body!)!["subscription"]!;
                    var product = Products.Single(p => (string?)p["handle"] == (string?)sent["product_handle"]);
                    var subscription = new JsonObject
                    {
                        ["id"] = _nextId++,
                        ["reference"] = (string?)sent["reference"],
                        ["state"] = "active",
                        ["currency"] = "USD",
                        ["product_price_in_cents"] = (long)product["price_in_cents"]!,
                        ["next_assessment_at"] = "2031-02-01T00:00:00Z",
                        ["current_period_ends_at"] = "2031-02-01T00:00:00Z",
                        ["created_at"] = "2031-01-01T00:00:00Z",
                        ["product"] = product.DeepClone(),
                        ["customer"] = _customers.Single(c => (int)c["id"]! == (int)sent["customer_id"]!).DeepClone()
                    };
                    _subscriptions.Add(subscription);
                    return Created("subscription", subscription);

                default:
                    var parts = uri.AbsolutePath.Split('/');
                    if (operation.StartsWith("GET /customers/") && parts[^1] == "subscriptions.json")
                    {
                        var id = int.Parse(parts[^2]);
                        return Ok(new JsonArray(_subscriptions.Where(s => (int)s["customer"]!["id"]! == id)
                            .Select(s => (JsonNode)new JsonObject { ["subscription"] = s.DeepClone() }).ToArray()));
                    }
                    return Json(HttpStatusCode.NotFound, "\"not found\"");
            }
        }
    }

    private static HttpResponseMessage Ok(JsonNode node) => Json(HttpStatusCode.OK, node.ToJsonString());

    private static HttpResponseMessage Created(string name, JsonObject item) =>
        Json(HttpStatusCode.Created, new JsonObject { [name] = item.DeepClone() }.ToJsonString());

    private static HttpResponseMessage Found(string name, JsonObject? item) => item == null
        ? Json(HttpStatusCode.NotFound, "")
        : Ok(new JsonObject { [name] = item.DeepClone() });
}
