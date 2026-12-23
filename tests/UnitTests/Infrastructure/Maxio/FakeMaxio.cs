using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

/// <summary>
/// An in-memory Maxio site that mirrors the sandbox behavior the integration relies on: references are unique,
/// case-insensitive, reserved while a creation is in flight, and kept by canceled subscriptions.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    private readonly object _sync = new();
    private readonly HashSet<string> _subscriptionReferences = new(StringComparer.OrdinalIgnoreCase);
    private int _nextId = 1000;

    public List<JsonObject> Products { get; } = new();
    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();
    public List<HttpRequestMessage> Requests { get; } = new();
    public List<JsonNode> SubscriptionPosts { get; } = new();
    public TimeSpan SubscriptionCreationTime { get; set; } = TimeSpan.Zero;

    /// <summary>Subscriptions get created, but the caller sees a gateway timeout.</summary>
    public bool LoseSubscriptionResponses { get; set; }

    /// <summary>Lets a test answer a request itself; return null to fall through to the fake site.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?> Intercept { get; set; } = _ => null;

    public FakeMaxio()
    {
        AddProduct("eshop-pro", "Pro Plan", 29900);
        AddProduct("basic-plan", "Basic Plan", 2900);
    }

    public JsonObject AddProduct(string? handle, string name, long priceInCents)
    {
        var product = new JsonObject
        {
            ["id"] = _nextId++, ["name"] = name, ["handle"] = handle, ["price_in_cents"] = priceInCents,
            ["interval"] = 1, ["interval_unit"] = "month", ["require_credit_card"] = false, ["archived_at"] = null
        };
        Products.Add(product);
        return product;
    }

    public static HttpResponseMessage Respond(HttpStatusCode statusCode, string body = "") =>
        new(statusCode) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        lock (_sync)
        {
            Requests.Add(request);
            if (Intercept(request) is { } response)
            {
                return response;
            }
        }

        var path = request.RequestUri!.AbsolutePath;
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
        switch (request.Method.Method, path)
        {
            case ("GET", "/product_families/handle:eshop-subscribe/products.json"):
                var page = int.Parse(query["page"]!);
                var perPage = int.Parse(query["per_page"]!);
                return List("product", Products.Skip((page - 1) * perPage).Take(perPage));

            case ("GET", "/customers/lookup.json"):
                lock (_sync)
                {
                    var match = Customers.Find(customer => Same(customer["reference"], query["reference"]));
                    return match is null ? Respond(HttpStatusCode.NotFound) : Single("customer", match, HttpStatusCode.OK);
                }

            case ("POST", "/customers.json"):
                lock (_sync)
                {
                    var customer = body!["customer"]!.DeepClone().AsObject();
                    if (Customers.Exists(existing => Same(existing["reference"], (string?)customer["reference"])))
                    {
                        return ReferenceTaken();
                    }

                    customer["id"] = _nextId++;
                    Customers.Add(customer);
                    return Single("customer", customer, HttpStatusCode.Created);
                }

            case ("GET", _) when path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json"):
                lock (_sync)
                {
                    var customerId = int.Parse(path.Split('/')[2]);
                    return List("subscription", Subscriptions.Where(subscription => (int)subscription["customer"]!["id"]! == customerId));
                }

            case ("POST", "/subscriptions.json"):
                return await CreateSubscriptionAsync(body!["subscription"]!);

            default:
                return Respond(HttpStatusCode.NotFound);
        }
    }

    private async Task<HttpResponseMessage> CreateSubscriptionAsync(JsonNode attributes)
    {
        lock (_sync)
        {
            SubscriptionPosts.Add(attributes);
            if ((string?)attributes["payment_collection_method"] != "remittance")
            {
                return Respond(HttpStatusCode.UnprocessableEntity, """{"errors":["No payment method was on file for the $299.00 balance"]}""");
            }

            if (!_subscriptionReferences.Add((string)attributes["reference"]!))
            {
                return ReferenceTaken();
            }
        }

        await Task.Delay(SubscriptionCreationTime);

        lock (_sync)
        {
            var product = Products.Single(product => Same(product["handle"], (string?)attributes["product_handle"]));
            var subscription = new JsonObject
            {
                ["id"] = _nextId++, ["state"] = "active", ["reference"] = (string?)attributes["reference"], ["currency"] = "USD",
                ["product_price_in_cents"] = (long)product["price_in_cents"]!, ["cancel_at_end_of_period"] = false,
                ["created_at"] = $"2026-12-01T00:00:{Subscriptions.Count:00}+05:00",
                ["next_assessment_at"] = "2027-01-01T00:00:00+05:00", ["current_period_ends_at"] = "2027-01-01T00:00:00+05:00",
                ["customer"] = new JsonObject { ["id"] = (int)attributes["customer_id"]! }, ["product"] = product.DeepClone()
            };
            Subscriptions.Add(subscription);
            return LoseSubscriptionResponses
                ? Respond(HttpStatusCode.GatewayTimeout)
                : Single("subscription", subscription, HttpStatusCode.Created);
        }
    }

    private static bool Same(JsonNode? node, string? value) => string.Equals((string?)node, value, StringComparison.OrdinalIgnoreCase);

    private static HttpResponseMessage ReferenceTaken() =>
        Respond(HttpStatusCode.UnprocessableEntity, """{"errors":["Reference: must be unique - that value has been taken."]}""");

    private static HttpResponseMessage Single(string name, JsonObject item, HttpStatusCode statusCode) =>
        Respond(statusCode, new JsonObject { [name] = item.DeepClone() }.ToJsonString());

    private static HttpResponseMessage List(string name, IEnumerable<JsonObject> items) =>
        Respond(HttpStatusCode.OK, new JsonArray(items.Select(item => (JsonNode)new JsonObject { [name] = item.DeepClone() }).ToArray()).ToJsonString());
}
