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
/// An in-memory stand-in for the parts of the Maxio API that the application uses, so tests need neither network nor credentials.
/// </summary>
internal class FakeMaxio : HttpMessageHandler
{
    public const string BASE_URL = "https://maxio.test/some/prefix";
    public const string FAMILY = "test-family";
    public const string API_KEY = "test-key";

    private readonly object _lock = new();
    private int _nextId = 100;

    public List<JsonObject> Products { get; } = new()
    {
        Product("gold", 4950),
        Product("silver", 1000),
        Product("card-only", 500, requireCreditCard: true),
        Product("retired", 100, archivedAt: "2024-01-01T00:00:00Z")
    };
    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();
    public List<HttpRequestMessage> Requests { get; } = new();

    /// <summary>Statuses to answer with, in order, before behaving normally.</summary>
    public Queue<HttpStatusCode> Failures { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        lock (_lock)
        {
            Requests.Add(request);
            if (Failures.TryDequeue(out var failure))
            {
                return Json(failure, new JsonObject { ["errors"] = new JsonArray("internal detail") });
            }

            var expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{API_KEY}:X"));
            if (request.Headers.Authorization?.ToString() != expected)
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            return Route(request, body);
        }
    }

    private HttpResponseMessage Route(HttpRequestMessage request, JsonNode? body)
    {
        var url = request.RequestUri!.GetLeftPart(UriPartial.Path);
        Assert(url.StartsWith(BASE_URL + "/"), $"{url} is not below the configured base URL");
        var path = Uri.UnescapeDataString(url[(BASE_URL.Length + 1)..]);
        var reference = HttpUtility.ParseQueryString(request.RequestUri.Query)["reference"];

        switch ($"{request.Method} {path}")
        {
            case "GET site.json":
                return Json(HttpStatusCode.OK, new JsonObject { ["site"] = new JsonObject { ["currency"] = "EUR" } });

            case $"GET product_families/handle:{FAMILY}/products.json":
                return Json(HttpStatusCode.OK, Wrap("product", Products));

            case "GET customers/lookup.json":
                return Lookup("customer", Customers, reference);

            case "GET subscriptions/lookup.json":
                return Lookup("subscription", Subscriptions, reference);

            case "POST customers.json":
                return Create("customer", Customers, (JsonObject)body!["customer"]!.DeepClone());

            case "POST subscriptions.json":
                var input = body!["subscription"]!;
                Assert((string?)input["payment_collection_method"] == "remittance", "no card on file, so must be invoiced");
                var product = Products.Single(p => (string?)p["handle"] == (string?)input["product_handle"]);
                return Create("subscription", Subscriptions, new JsonObject
                {
                    ["reference"] = (string?)input["reference"],
                    ["customer_id"] = (long)input["customer_id"]!,
                    ["state"] = "active",
                    ["currency"] = "EUR",
                    ["product_price_in_cents"] = (long)product["price_in_cents"]!,
                    ["created_at"] = "2030-01-31T03:00:00+05:00",
                    ["next_assessment_at"] = "2030-02-28T03:00:00+05:00",
                    ["product"] = product.DeepClone()
                });

            case var other when other.StartsWith("GET customers/") && other.EndsWith("/subscriptions.json"):
                var customerId = long.Parse(path.Split('/')[1]);
                return Json(HttpStatusCode.OK,
                    Wrap("subscription", Subscriptions.Where(s => (long)s["customer_id"]! == customerId)));

            default:
                return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private HttpResponseMessage Create(string kind, List<JsonObject> store, JsonObject item)
    {
        if (store.Any(i => (string?)i["reference"] == (string?)item["reference"]))
        {
            return Json(HttpStatusCode.UnprocessableEntity,
                new JsonObject { ["errors"] = new JsonArray("Reference: must be unique - that value has been taken.") });
        }
        item["id"] = _nextId++;
        store.Add(item);
        return Json(HttpStatusCode.Created, new JsonObject { [kind] = item.DeepClone() });
    }

    private static HttpResponseMessage Lookup(string kind, List<JsonObject> store, string? reference) =>
        store.SingleOrDefault(i => (string?)i["reference"] == reference) is { } found
            ? Json(HttpStatusCode.OK, new JsonObject { [kind] = found.DeepClone() })
            : new HttpResponseMessage(HttpStatusCode.NotFound);

    private static JsonArray Wrap(string kind, IEnumerable<JsonObject> items) =>
        new(items.Select(i => (JsonNode)new JsonObject { [kind] = i.DeepClone() }).ToArray());

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) =>
        new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };

    private static JsonObject Product(string handle, long cents, bool requireCreditCard = false, string? archivedAt = null) => new()
    {
        ["id"] = 1, ["handle"] = handle, ["name"] = handle + " plan", ["description"] = "", ["price_in_cents"] = cents,
        ["interval"] = 1, ["interval_unit"] = "month", ["require_credit_card"] = requireCreditCard, ["archived_at"] = archivedAt
    };

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
