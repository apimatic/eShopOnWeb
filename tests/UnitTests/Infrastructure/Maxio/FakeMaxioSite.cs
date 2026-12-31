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

namespace Microsoft.eShopWeb.Tests.Maxio;

/// <summary>
/// An in-memory stand-in for a Maxio site, shared by the unit and PublicApi integration tests. It reproduces the
/// behaviour the integration relies on: unique references (kept by ended subscriptions), 404 on lookup misses, and
/// refusal to start a priced plan with automatic collection and no card.
/// </summary>
public class FakeMaxioSite : HttpMessageHandler
{
    private readonly object _lock = new();
    private long _nextId = 1000;

    public List<JsonObject> Products { get; } = new()
    {
        Product("test-pro", "Test Pro", 29900),
        Product("test-basic", "Test Basic", 2900),
        Product("test-card-only", "Test Card Only", 500, requireCreditCard: true)
    };

    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();
    public List<HttpRequestMessage> Requests { get; } = new();

    /// <summary>Runs before normal handling; return a response to short-circuit it.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Intercept { get; set; }

    /// <summary>Runs after normal handling; may replace the response (e.g. to lose it).</summary>
    public Func<HttpRequestMessage, HttpResponseMessage, HttpResponseMessage>? InterceptResponse { get; set; }

    public static JsonObject Product(string handle, string name, long priceInCents, bool requireCreditCard = false) => new()
    {
        ["id"] = 1,
        ["name"] = name,
        ["handle"] = handle,
        ["price_in_cents"] = priceInCents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["archived_at"] = null,
        ["require_credit_card"] = requireCreditCard
    };

    public int CountRequests(HttpMethod method, string pathSuffix)
    {
        lock (_lock) return Requests.Count(r => r.Method == method && r.RequestUri!.AbsolutePath.EndsWith(pathSuffix));
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        await Task.Yield();

        lock (_lock)
        {
            Requests.Add(request);
            var response = Intercept?.Invoke(request) ?? Handle(request, body);
            return InterceptResponse?.Invoke(request, response) ?? response;
        }
    }

    private HttpResponseMessage Handle(HttpRequestMessage request, JsonNode? body)
    {
        var path = request.RequestUri!.AbsolutePath;
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);

        if (request.Method == HttpMethod.Post)
        {
            return path switch
            {
                "/customers.json" => CreateCustomer(body!["customer"]!.AsObject()),
                "/subscriptions.json" => CreateSubscription(body!["subscription"]!.AsObject()),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        }

        if (path == "/product_families/handle:test-family/products.json")
        {
            var size = int.Parse(query["per_page"]!);
            return Json(HttpStatusCode.OK, Wrap("product", Products.Skip((int.Parse(query["page"]!) - 1) * size).Take(size)));
        }

        if (path == "/site.json") return Json(HttpStatusCode.OK, new JsonObject { ["site"] = new JsonObject { ["currency"] = "USD" } });
        if (path == "/customers/lookup.json") return Lookup("customer", Customers, query["reference"]);
        if (path == "/subscriptions/lookup.json") return Lookup("subscription", Subscriptions, query["reference"]);

        if (path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json"))
        {
            var customerId = long.Parse(path.Split('/')[2]);
            return Json(HttpStatusCode.OK, Wrap("subscription", Subscriptions.Where(s => (long)s["customer"]!["id"]! == customerId)));
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private HttpResponseMessage CreateCustomer(JsonObject input)
    {
        foreach (var field in new[] { "first_name", "last_name", "email" })
        {
            if (string.IsNullOrEmpty((string?)input[field])) return Errors($"{field}: cannot be blank.");
        }
        if (IsTaken(Customers, input)) return Errors("Reference: must be unique - that value has been taken.");

        var customer = Copy(input);
        customer["id"] = _nextId++;
        Customers.Add(customer);
        return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = Copy(customer) });
    }

    private HttpResponseMessage CreateSubscription(JsonObject input)
    {
        if (IsTaken(Subscriptions, input)) return Errors("Reference: must be unique - that value has been taken.");

        var product = Products.Single(p => (string?)p["handle"] == (string?)input["product_handle"]);
        if ((bool)product["require_credit_card"]!) return Errors("Payment profile: cannot be blank.");
        if ((string?)input["payment_collection_method"] != "remittance") return Errors("No payment method was on file for the balance");

        var subscription = new JsonObject
        {
            ["id"] = _nextId++,
            ["state"] = "active",
            ["reference"] = (string?)input["reference"],
            ["product_price_in_cents"] = (long)product["price_in_cents"]!,
            ["currency"] = "USD",
            ["current_period_ends_at"] = "2030-02-01T10:00:00+05:00",
            ["next_assessment_at"] = "2030-02-01T10:00:00+05:00",
            ["created_at"] = "2030-01-01T10:00:00+05:00",
            ["canceled_at"] = null,
            ["cancel_at_end_of_period"] = false,
            ["product"] = Copy(product),
            ["customer"] = new JsonObject { ["id"] = (long)input["customer_id"]! }
        };
        Subscriptions.Add(subscription);
        return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = Copy(subscription) });
    }

    private static bool IsTaken(IEnumerable<JsonObject> items, JsonObject input) =>
        items.Any(item => string.Equals((string?)item["reference"], (string?)input["reference"], StringComparison.OrdinalIgnoreCase));

    private static HttpResponseMessage Lookup(string name, IEnumerable<JsonObject> items, string? reference)
    {
        var match = items.FirstOrDefault(item => string.Equals((string?)item["reference"], reference, StringComparison.OrdinalIgnoreCase));
        return match is null
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : Json(HttpStatusCode.OK, new JsonObject { [name] = Copy(match) });
    }

    private static JsonArray Wrap(string name, IEnumerable<JsonObject> items) =>
        new(items.Select(item => (JsonNode)new JsonObject { [name] = Copy(item) }).ToArray());

    private static JsonObject Copy(JsonNode node) => JsonNode.Parse(node.ToJsonString())!.AsObject();

    public static HttpResponseMessage Errors(params string[] errors) =>
        Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = JsonSerializer.SerializeToNode(errors) });

    public static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) =>
        new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
}
