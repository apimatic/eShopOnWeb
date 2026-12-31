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

public record FakeProduct(int Id, string? Handle, long PriceInCents, bool RequireCreditCard = false, bool Archived = false);

public class FakeSubscription
{
    public required int Id { get; init; }
    public required int CustomerId { get; init; }
    public required string? Reference { get; init; }
    public required FakeProduct Product { get; init; }
    public string State { get; set; } = "active";
}

public record RecordedRequest(HttpMethod Method, Uri Uri, string? Body);

/// <summary>
/// Stands in for Maxio behind the SDK's HttpClient. It keeps customers and subscriptions in memory, and
/// lets a test decide what happens to a request before or after it has taken effect.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    public const string BasePath = "/prefix";

    private readonly object _lock = new();
    private readonly Dictionary<string, int> _customers = new();
    private int _nextId = 1000;

    public List<FakeProduct> Products { get; } = new()
    {
        new(1, "pro", 29900),
        new(2, "basic", 2900),
        new(3, "card-only", 900, RequireCreditCard: true),
        new(4, "retired", 100, Archived: true),
        new(5, null, 100)
    };

    public List<FakeSubscription> Subscriptions { get; } = new();
    public bool RelationshipInvoicing { get; set; } = true;
    public ConcurrentQueue<RecordedRequest> Requests { get; } = new();

    /// <summary>Answers a request instead of the fake, when it returns a response or throws.</summary>
    public Func<RecordedRequest, HttpResponseMessage?>? Before { get; set; }

    /// <summary>Runs once a request has taken effect; throwing loses the response on its way back.</summary>
    public Action<RecordedRequest>? After { get; set; }

    public TimeSpan CreateDelay { get; set; }

    public int CustomerPosts => Count(HttpMethod.Post, "/customers.json");
    public int SubscriptionPosts => Count(HttpMethod.Post, "/subscriptions.json");

    public string LastSubscriptionBody => Requests.Last(r => Is(r, HttpMethod.Post, "/subscriptions.json")).Body!;

    public static bool Is(RecordedRequest request, HttpMethod method, string path) =>
        request.Method == method && request.Uri.AbsolutePath == BasePath + path;

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public void AddSubscription(int customerId, string? reference, string productHandle, string state) =>
        Subscriptions.Add(new FakeSubscription
        {
            Id = Interlocked.Increment(ref _nextId),
            CustomerId = customerId,
            Reference = reference,
            Product = Products.Single(p => p.Handle == productHandle),
            State = state
        });

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken cancellationToken)
    {
        var request = new RecordedRequest(message.Method, message.RequestUri!,
            message.Content is null ? null : await message.Content.ReadAsStringAsync(cancellationToken));
        Requests.Enqueue(request);

        var response = Before?.Invoke(request);
        if (response is null)
        {
            if (request.Method == HttpMethod.Post)
            {
                await Task.Delay(CreateDelay, cancellationToken);
            }

            lock (_lock)
            {
                response = Handle(request);
            }

            After?.Invoke(request);
        }

        response.RequestMessage = message;
        return response;
    }

    private HttpResponseMessage Handle(RecordedRequest request)
    {
        var path = request.Uri.AbsolutePath[BasePath.Length..];
        var query = HttpUtility.ParseQueryString(request.Uri.Query);

        return (request.Method.Method, Uri.UnescapeDataString(path)) switch
        {
            ("GET", "/site.json") => Ok(new { site = new { currency = "USD", relationship_invoicing_enabled = RelationshipInvoicing } }),
            ("GET", "/product_families/handle:test-family/products.json") => Ok(Products
                .Skip((int.Parse(query["page"]!) - 1) * int.Parse(query["per_page"]!))
                .Take(int.Parse(query["per_page"]!))
                .Select(p => new { product = ProductJson(p) })),
            ("GET", "/customers/lookup.json") => _customers.TryGetValue(query["reference"]!, out var id)
                ? Ok(CustomerJson(id, query["reference"]!))
                : new HttpResponseMessage(HttpStatusCode.NotFound),
            ("POST", "/customers.json") => CreateCustomer(JsonNode.Parse(request.Body!)!["customer"]!),
            ("GET", "/subscriptions/lookup.json") => Subscriptions.SingleOrDefault(s => s.Reference == query["reference"]) is { } found
                ? Ok(SubscriptionJson(found))
                : new HttpResponseMessage(HttpStatusCode.NotFound),
            ("POST", "/subscriptions.json") => CreateSubscription(JsonNode.Parse(request.Body!)!["subscription"]!),
            ("GET", var p) when p.StartsWith("/customers/") && p.EndsWith("/subscriptions.json") => Ok(Subscriptions
                .Where(s => s.CustomerId == int.Parse(p.Split('/')[2]))
                .Select(SubscriptionJson)),
            _ => new HttpResponseMessage(HttpStatusCode.NotImplemented)
        };
    }

    private HttpResponseMessage CreateCustomer(JsonNode customer)
    {
        var reference = (string)customer["reference"]!;
        if (_customers.ContainsKey(reference))
        {
            return Json(HttpStatusCode.UnprocessableEntity, """{"errors":["Reference: must be unique"]}""");
        }

        _customers[reference] = ++_nextId;
        return Json(HttpStatusCode.Created, JsonSerializer.Serialize(CustomerJson(_nextId, reference)));
    }

    // Deliberately accepts a reference twice: nothing in the SDK's documentation says Maxio would not.
    private HttpResponseMessage CreateSubscription(JsonNode subscription)
    {
        AddSubscription((int)subscription["customer_id"]!, (string?)subscription["reference"],
            (string)subscription["product_handle"]!, "active");
        return Json(HttpStatusCode.Created, JsonSerializer.Serialize(SubscriptionJson(Subscriptions[^1])));
    }

    private static object CustomerJson(int id, string reference) => new { customer = new { id, reference } };

    private static object ProductJson(FakeProduct p) => new
    {
        id = p.Id,
        handle = p.Handle,
        name = $"Plan {p.Id}",
        price_in_cents = p.PriceInCents,
        interval = 1,
        interval_unit = "month",
        require_credit_card = p.RequireCreditCard,
        archived_at = p.Archived ? "2026-01-01T00:00:00Z" : null
    };

    private static object SubscriptionJson(FakeSubscription s) => new
    {
        subscription = new
        {
            id = s.Id,
            reference = s.Reference,
            state = s.State,
            currency = "USD",
            product_price_in_cents = s.Product.PriceInCents,
            next_assessment_at = "2027-01-31T00:00:00Z",
            product = ProductJson(s.Product)
        }
    };

    private static HttpResponseMessage Ok(object body) => Json(HttpStatusCode.OK, JsonSerializer.Serialize(body));

    private int Count(HttpMethod method, string path) => Requests.Count(r => Is(r, method, path));
}
