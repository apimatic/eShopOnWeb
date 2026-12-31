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
/// In-memory stand-in for the Maxio API, reproducing behaviour observed on a real sandbox site: references are
/// unique and stay taken after a cancellation, lookups miss with an empty 404, and canceled subscriptions keep
/// their next_assessment_at.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    public const string BaseUrl = "https://maxio.test/prefix";
    public const string FamilyHandle = "test-family";
    public const string ApiKey = "test-key";

    private readonly object _lock = new();
    private readonly List<JsonObject> _customers = new();
    private readonly List<JsonObject> _subscriptions = new();

    public HttpStatusCode? FailWith { get; set; }
    public int CustomerCount => _customers.Count;
    public int SubscriptionCount => _subscriptions.Count;
    public JsonObject? LastSubscriptionRequest { get; private set; }

    public void CancelAll()
    {
        foreach (var subscription in _subscriptions)
        {
            subscription["state"] = "canceled";
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await Task.Delay(20, cancellationToken); // lets concurrent requests interleave between calls

        if (FailWith != null)
        {
            return new HttpResponseMessage(FailWith.Value);
        }
        var expected = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ApiKey}:x"));
        if (request.Headers.Authorization?.Scheme != "Basic" || request.Headers.Authorization.Parameter != expected)
        {
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }

        var body = request.Content == null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken))!.AsObject();
        var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
        lock (_lock)
        {
            return $"{request.Method} {request.RequestUri.AbsolutePath}" switch
            {
                "GET /prefix/site.json" => Json(HttpStatusCode.OK, new JsonObject { ["site"] = new JsonObject { ["currency"] = "EUR" } }),
                $"GET /prefix/product_families/handle:{FamilyHandle}/products.json" =>
                    Json(HttpStatusCode.OK, Wrap("product", new[] { Product("pro", 29900, false), Product("basic", 1250, false), Product("card-only", 500, true) })),
                "GET /prefix/customers/lookup.json" => Lookup("customer", _customers, query["reference"]!),
                "GET /prefix/subscriptions/lookup.json" => Lookup("subscription", _subscriptions, query["reference"]!),
                "POST /prefix/customers.json" => Create("customer", _customers, body!["customer"]!.AsObject()),
                "POST /prefix/subscriptions.json" => CreateSubscription(body!["subscription"]!.AsObject()),
                var other when other.EndsWith("/subscriptions.json") => Json(HttpStatusCode.OK, Wrap("subscription",
                    _subscriptions.Where(s => other.Contains($"/customers/{s["customer_id"]}/")))),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        }
    }

    private HttpResponseMessage CreateSubscription(JsonObject request)
    {
        LastSubscriptionRequest = (JsonObject)request.DeepClone();
        request["state"] = "active";
        request["currency"] = "EUR";
        request["product_price_in_cents"] = 29900;
        request["next_assessment_at"] = "2030-02-01T10:00:00+05:00";
        request["current_period_ends_at"] = "2030-02-01T10:00:00+05:00";
        request["product"] = Product((string)request["product_handle"]!, 29900, false);
        return Create("subscription", _subscriptions, request);
    }

    private static HttpResponseMessage Create(string kind, List<JsonObject> store, JsonObject item)
    {
        if (store.Any(existing => (string?)existing["reference"] == (string?)item["reference"]))
        {
            return Json(HttpStatusCode.UnprocessableEntity,
                new JsonObject { ["errors"] = new JsonArray("Reference: must be unique - that value has been taken.") });
        }
        item = (JsonObject)item.DeepClone();
        item["id"] = store.Count + 1;
        store.Add(item);
        return Json(HttpStatusCode.Created, new JsonObject { [kind] = item.DeepClone() });
    }

    private static HttpResponseMessage Lookup(string kind, List<JsonObject> store, string reference)
    {
        var match = store.SingleOrDefault(item => (string?)item["reference"] == reference);
        return match == null
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : Json(HttpStatusCode.OK, new JsonObject { [kind] = match.DeepClone() });
    }

    private static JsonObject Product(string handle, int price, bool requiresCard) => new()
    {
        ["handle"] = handle,
        ["name"] = handle + " plan",
        ["price_in_cents"] = price,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["require_credit_card"] = requiresCard
    };

    private static JsonArray Wrap(string kind, IEnumerable<JsonObject> items)
        => new(items.Select(item => (JsonNode)new JsonObject { [kind] = item.DeepClone() }).ToArray());

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode body)
        => new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
}
