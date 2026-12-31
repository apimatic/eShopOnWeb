using System;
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
/// Stands in for the Maxio API, reproducing the behavior of a real site that the application relies on.
/// </summary>
internal class FakeMaxio : HttpMessageHandler
{
    public const string BaseUrl = "https://maxio.test/some/path";
    public const string ApiKey = "test-key";
    public const string ProductFamily = "test-family";

    private readonly object _lock = new();
    private readonly HashSet<string> _references = new();
    private long _nextId = 100;

    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();
    public Dictionary<string, JsonObject> Products { get; } = new()
    {
        ["pro"] = Product("pro", "Pro Plan", 29900, false),
        ["basic"] = Product("basic", "Basic Plan", 2950, false),
        ["gold"] = Product("gold", "Gold Plan", 1250, true)
    };

    /// <summary>Returning a response from here overrides the regular behavior.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?> Intercept { get; set; } = _ => null;

    /// <summary>Fails after having created the subscription, like a request that times out.</summary>
    public bool LoseCreateSubscriptionResponse { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await Task.Delay(20, cancellationToken);

        if (Intercept(request) is { } response)
        {
            return response;
        }

        var expectedCredentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ApiKey}:X"));
        if (request.Headers.Authorization?.Scheme != "Basic" || request.Headers.Authorization.Parameter != expectedCredentials)
        {
            return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("HTTP Basic: Access denied.") };
        }

        var url = request.RequestUri!.GetLeftPart(UriPartial.Path);
        if (!url.StartsWith(BaseUrl + "/"))
        {
            return NotFound();
        }

        var path = url[BaseUrl.Length..];
        var reference = HttpUtility.ParseQueryString(request.RequestUri.Query)["reference"];
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));

        return (request.Method.Method, path) switch
        {
            ("GET", "/site.json") => Json(new JsonObject { ["site"] = new JsonObject { ["currency"] = "EUR" } }),
            ("GET", $"/product_families/handle:{ProductFamily}/products.json") => Json(List("product", Products.Values)),
            ("GET", "/customers/lookup.json") => Find("customer", Customers, reference),
            ("GET", "/subscriptions/lookup.json") => Find("subscription", Subscriptions, reference),
            ("GET", _) when path.StartsWith("/customers/") => ListSubscriptions(long.Parse(path.Split('/')[2])),
            ("POST", "/customers.json") => CreateCustomer(body!["customer"]!.AsObject()),
            ("POST", "/subscriptions.json") => await CreateSubscriptionAsync(body!["subscription"]!.AsObject()),
            _ => NotFound()
        };
    }

    private HttpResponseMessage CreateCustomer(JsonObject customer)
    {
        lock (_lock)
        {
            if (!_references.Add("customer " + customer["reference"])) return ReferenceTaken();
            customer = customer.DeepClone().AsObject();
            customer["id"] = _nextId++;
            Customers.Add(customer);
            return Json(new JsonObject { ["customer"] = customer.DeepClone() }, HttpStatusCode.Created);
        }
    }

    private async Task<HttpResponseMessage> CreateSubscriptionAsync(JsonObject request)
    {
        lock (_lock)
        {
            if (!_references.Add("subscription " + request["reference"])) return ReferenceTaken();
        }

        // The reference is taken before the subscription becomes visible.
        await Task.Delay(50);

        lock (_lock)
        {
            if ((string?)request["payment_collection_method"] != "remittance")
            {
                return Errors("No payment method was on file for the $299.00 balance");
            }

            var product = Products[(string)request["product_handle"]!];
            var subscription = new JsonObject
            {
                ["id"] = _nextId++,
                ["customer_id"] = (long)request["customer_id"]!,
                ["reference"] = (string?)request["reference"],
                ["state"] = "active",
                ["currency"] = "EUR",
                ["product_price_in_cents"] = (long)product["price_in_cents"]!,
                ["next_assessment_at"] = "2030-02-01T03:00:00+05:00",
                ["created_at"] = "2030-01-01T03:00:00+05:00",
                ["cancel_at_end_of_period"] = null,
                ["product"] = product.DeepClone()
            };
            Subscriptions.Add(subscription);

            return LoseCreateSubscriptionResponse
                ? new HttpResponseMessage(HttpStatusCode.GatewayTimeout)
                : Json(new JsonObject { ["subscription"] = subscription.DeepClone() }, HttpStatusCode.Created);
        }
    }

    private HttpResponseMessage ListSubscriptions(long customerId)
    {
        lock (_lock)
        {
            return Json(List("subscription", Subscriptions.Where(s => (long)s["customer_id"]! == customerId)));
        }
    }

    private HttpResponseMessage Find(string name, IEnumerable<JsonObject> records, string? reference)
    {
        lock (_lock)
        {
            var match = records.FirstOrDefault(r => (string?)r["reference"] == reference);
            return match is null ? NotFound() : Json(new JsonObject { [name] = match.DeepClone() });
        }
    }

    private static JsonObject Product(string handle, string name, long priceInCents, bool requiresCard) => new()
    {
        ["handle"] = handle,
        ["name"] = name,
        ["description"] = null,
        ["price_in_cents"] = priceInCents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["require_credit_card"] = requiresCard,
        ["archived_at"] = null
    };

    private static JsonArray List(string name, IEnumerable<JsonObject> records)
        => new(records.Select(r => (JsonNode)new JsonObject { [name] = r.DeepClone() }).ToArray());

    private static HttpResponseMessage ReferenceTaken() => Errors("Reference: must be unique - that value has been taken.");

    private static HttpResponseMessage Errors(string error)
        => Json(new JsonObject { ["errors"] = new JsonArray(error) }, HttpStatusCode.UnprocessableEntity);

    private static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound);

    private static HttpResponseMessage Json(JsonNode content, HttpStatusCode statusCode = HttpStatusCode.OK)
        => new(statusCode) { Content = new StringContent(content.ToJsonString(), Encoding.UTF8, "application/json") };
}
