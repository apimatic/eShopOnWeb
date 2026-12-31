using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// In-memory stand-in for the Maxio operations the app uses. Like the real service, it reserves references
/// permanently and keeps reporting an assessment date for canceled subscriptions.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    private readonly object _lock = new();
    private long _nextId = 1000;

    public const string FamilyHandle = "test-family";

    public ConcurrentQueue<HttpRequestMessage> Requests { get; } = new();
    public List<JsonObject> Products { get; } = new();
    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();
    public List<JsonObject> CreateSubscriptionBodies { get; } = new();
    public bool RelationshipInvoicing { get; set; } = true;

    /// <summary>Lets a test answer a request itself. Runs before the request is processed.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Intercept { get; set; }

    /// <summary>Lets a test replace the response of a request that was processed, as when a response is lost.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? InterceptResponse { get; set; }

    public FakeMaxio()
    {
        AddProduct("pro", 29900);
        AddProduct("basic", 2950);
    }

    public JsonObject AddProduct(string? handle, long priceInCents)
    {
        var product = new JsonObject
        {
            ["id"] = _nextId++,
            ["name"] = $"{handle} plan",
            ["handle"] = handle,
            ["description"] = null,
            ["price_in_cents"] = priceInCents,
            ["interval"] = 1,
            ["interval_unit"] = "month",
            ["initial_charge_in_cents"] = null,
            ["archived_at"] = null,
            ["require_credit_card"] = false
        };
        Products.Add(product);
        return product;
    }

    public int CountRequests(HttpMethod method, string pathSuffix) =>
        Requests.Count(request => request.Method == method && request.RequestUri!.AbsolutePath.EndsWith(pathSuffix));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Enqueue(request);
        if (Intercept?.Invoke(request) is { } intercepted)
        {
            intercepted.RequestMessage = request;
            return intercepted;
        }

        var body = request.Content is null ? null : await request.Content.ReadFromJsonAsync<JsonObject>(cancellationToken);
        await Task.Delay(20, cancellationToken); // Gives concurrent requests a chance to interleave.

        HttpResponseMessage response;
        lock (_lock)
        {
            response = Process(request, body);
        }

        response = InterceptResponse?.Invoke(request) ?? response;
        response.RequestMessage = request;
        return response;
    }

    private HttpResponseMessage Process(HttpRequestMessage request, JsonObject? body)
    {
        var path = request.RequestUri!.AbsolutePath;
        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);

        if (request.Method == HttpMethod.Post)
        {
            return path switch
            {
                "/customers.json" => CreateCustomer(body!["customer"]!.AsObject()),
                "/subscriptions.json" => CreateSubscription(body!["subscription"]!.AsObject()),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        }

        switch (path)
        {
            case "/site.json":
                return Json(new JsonObject
                {
                    ["site"] = new JsonObject { ["currency"] = "EUR", ["relationship_invoicing_enabled"] = RelationshipInvoicing }
                });
            case $"/product_families/handle:{FamilyHandle}/products.json":
                var pageSize = int.Parse(query["per_page"]!);
                var page = Products.Skip((int.Parse(query["page"]!) - 1) * pageSize).Take(pageSize);
                return Json(ToArray("product", page));
            case "/customers/lookup.json":
                return Lookup("customer", Customers, query["reference"]);
            case "/subscriptions/lookup.json":
                return Lookup("subscription", Subscriptions, query["reference"]);
        }

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments is ["customers", var customerId, "subscriptions.json"]
            ? Json(ToArray("subscription", Subscriptions.Where(s => s["customer_id"]!.ToString() == customerId)))
            : new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private HttpResponseMessage CreateCustomer(JsonObject attributes)
    {
        if (IsTaken(Customers, attributes))
        {
            return ReferenceTaken();
        }

        var customer = (JsonObject)attributes.DeepClone();
        customer["id"] = _nextId++;
        Customers.Add(customer);
        return Json(new JsonObject { ["customer"] = customer.DeepClone() }, HttpStatusCode.Created);
    }

    private HttpResponseMessage CreateSubscription(JsonObject attributes)
    {
        CreateSubscriptionBodies.Add((JsonObject)attributes.DeepClone());
        if (IsTaken(Subscriptions, attributes))
        {
            return ReferenceTaken();
        }

        var product = Products.Single(p => p["handle"]?.ToString() == attributes["product_handle"]!.ToString());
        if (attributes["payment_collection_method"] is null)
        {
            return Rejected("No payment method was on file for the balance");
        }

        var subscription = new JsonObject
        {
            ["id"] = _nextId++,
            ["state"] = "active",
            ["reference"] = attributes["reference"]!.ToString(),
            ["customer_id"] = attributes["customer_id"]!.GetValue<long>(),
            ["product_price_in_cents"] = product["price_in_cents"]!.GetValue<long>(),
            ["currency"] = "EUR",
            ["next_assessment_at"] = "2030-02-01T10:00:00+05:00",
            ["current_period_started_at"] = "2030-01-01T10:00:00+05:00",
            ["current_period_ends_at"] = "2030-02-01T10:00:00+05:00",
            ["cancel_at_end_of_period"] = false,
            ["created_at"] = DateTimeOffset.UtcNow.ToString("O"),
            ["product"] = product.DeepClone()
        };
        Subscriptions.Add(subscription);
        return Json(new JsonObject { ["subscription"] = subscription.DeepClone() }, HttpStatusCode.Created);
    }

    private static bool IsTaken(IEnumerable<JsonObject> records, JsonObject attributes) =>
        records.Any(record => record["reference"]!.ToString() == attributes["reference"]!.ToString());

    private static HttpResponseMessage ReferenceTaken() =>
        Rejected("Reference: must be unique - that value has been taken.");

    public static HttpResponseMessage Rejected(string error) =>
        Json(new JsonObject { ["errors"] = new JsonArray(error) }, HttpStatusCode.UnprocessableEntity);

    private static HttpResponseMessage Lookup(string name, IEnumerable<JsonObject> records, string? reference) =>
        records.SingleOrDefault(record => record["reference"]!.ToString() == reference) is { } match
            ? Json(new JsonObject { [name] = match.DeepClone() })
            : new HttpResponseMessage(HttpStatusCode.NotFound);

    private static JsonArray ToArray(string name, IEnumerable<JsonObject> records) =>
        new(records.Select(record => (JsonNode)new JsonObject { [name] = record.DeepClone() }).ToArray());

    private static HttpResponseMessage Json(JsonNode body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = JsonContent.Create(body) };
}
