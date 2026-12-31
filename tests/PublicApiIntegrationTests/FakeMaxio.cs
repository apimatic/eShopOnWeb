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

namespace PublicApiIntegrationTests;

/// <summary>Answers the Maxio calls the app makes, keeping customers and subscriptions in memory.</summary>
public class FakeMaxio : HttpMessageHandler
{
    public record Call(HttpMethod Method, Uri Uri, string? Authorization, string? Body);

    private readonly object _lock = new();
    private readonly List<JsonObject> _customers = new();
    private readonly List<JsonObject> _subscriptions = new();
    private int _nextId = 1000;

    public ConcurrentQueue<Call> Calls { get; } = new();

    public List<JsonObject> Products { get; } = new()
    {
        Product(1, "pro", "Pro", 29900),
        Product(2, "basic", "Basic", 2900),
        Product(3, "card-only", "Card only", 500, requireCreditCard: true),
        Product(4, "retired", "Retired", 100, archivedAt: "2024-01-01T00:00:00Z"),
        Product(5, null, "No handle", 100),
    };

    /// <summary>Runs before a request is handled; returning a response (or throwing) replaces the normal answer.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Before { get; set; }
    /// <summary>Runs after a request was handled, to lose or replace the answer to something Maxio did do.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? After { get; set; }

    public int Count(HttpMethod method, string path) => Calls.Count(c => c.Method == method && c.Uri.AbsolutePath.EndsWith(path));

    public void SetState(int subscriptionId, string state)
    {
        lock (_lock)
        {
            _subscriptions.Single(s => (int)s["id"]! == subscriptionId)["state"] = state;
        }
    }

    public static JsonObject Product(int id, string? handle, string name, long cents, bool requireCreditCard = false, string? archivedAt = null) => new()
    {
        ["id"] = id,
        ["handle"] = handle,
        ["name"] = name,
        ["price_in_cents"] = cents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["require_credit_card"] = requireCreditCard,
        ["archived_at"] = archivedAt
    };

    public static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) =>
        new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Calls.Enqueue(new Call(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), body));

        // Long enough for concurrent requests to overlap.
        await Task.Delay(20, cancellationToken);

        var response = Before?.Invoke(request);
        if (response is null)
        {
            lock (_lock)
            {
                response = Handle(request, body is null ? null : JsonNode.Parse(body)!.AsObject());
            }
            response = After?.Invoke(request) ?? response;
        }
        response.RequestMessage = request;
        return response;
    }

    private HttpResponseMessage Handle(HttpRequestMessage request, JsonObject? body)
    {
        var path = request.RequestUri!.AbsolutePath;
        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);

        if (path.EndsWith("/site.json"))
        {
            return Json(HttpStatusCode.OK, new JsonObject { ["site"] = new JsonObject { ["currency"] = "EUR", ["relationship_invoicing_enabled"] = true, ["test"] = true } });
        }
        if (path.EndsWith("/products.json"))
        {
            var skip = (int.Parse(query["page"]!) - 1) * int.Parse(query["per_page"]!);
            return Json(HttpStatusCode.OK, new JsonArray(Products.Skip(skip).Take(int.Parse(query["per_page"]!))
                .Select(p => (JsonNode)Wrap("product", p)).ToArray()));
        }
        if (path.EndsWith("/customers/lookup.json"))
        {
            return Found("customer", _customers.FirstOrDefault(c => (string?)c["reference"] == query["reference"]));
        }
        if (path.EndsWith("/subscriptions/lookup.json"))
        {
            return Found("subscription", _subscriptions.FirstOrDefault(s => (string?)s["reference"] == query["reference"]));
        }
        if (path.EndsWith("/customers.json"))
        {
            return Create("customer", _customers, (JsonObject)body!["customer"]!.DeepClone());
        }
        if (path.EndsWith("/subscriptions.json") && request.Method == HttpMethod.Post)
        {
            var subscription = (JsonObject)body!["subscription"]!.DeepClone();
            var product = Products.Single(p => (string?)p["handle"] == (string?)subscription["product_handle"]);
            subscription["product"] = product.DeepClone();
            subscription["product_price_in_cents"] = (long)product["price_in_cents"]!;
            subscription["state"] = "active";
            subscription["next_assessment_at"] = "2030-02-01T00:00:00Z";
            return Create("subscription", _subscriptions, subscription);
        }
        if (path.EndsWith("/subscriptions.json"))
        {
            var customerId = int.Parse(path.Split('/')[^2]);
            return Json(HttpStatusCode.OK, new JsonArray(_subscriptions.Where(s => (int)s["customer_id"]! == customerId)
                .Select(s => (JsonNode)Wrap("subscription", s)).ToArray()));
        }
        throw new InvalidOperationException($"Unexpected Maxio call: {request.Method} {path}");
    }

    private HttpResponseMessage Create(string name, List<JsonObject> records, JsonObject record)
    {
        if (records.Any(r => (string?)r["reference"] == (string?)record["reference"]))
        {
            return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Reference: must be unique - that value has been taken.") });
        }
        record["id"] = ++_nextId;
        records.Add(record);
        return Json(HttpStatusCode.Created, Wrap(name, record));
    }

    private static HttpResponseMessage Found(string name, JsonObject? record) =>
        record is null ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") } : Json(HttpStatusCode.OK, Wrap(name, record));

    private static JsonObject Wrap(string name, JsonObject record) => new() { [name] = record.DeepClone() };
}
