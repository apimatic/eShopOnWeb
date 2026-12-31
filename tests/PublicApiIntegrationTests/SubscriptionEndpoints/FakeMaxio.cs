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
/// An in-memory stand-in for the parts of a Maxio site we use, behaving like the real one where it matters: references are
/// unique, and customers without a card cannot be billed automatically.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    public const string BASE_PATH = "/nested/base";
    public const string FAMILY = "test-family";

    private readonly object _sync = new();
    private readonly List<JsonObject> _customers = new();
    private readonly List<JsonObject> _subscriptions = new();

    public List<(HttpMethod Method, string Path, string? Authorization, JsonNode? Body)> Requests { get; } = new();

    /// <summary>Replaces the response to a request that has been processed; return null to leave it.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?> Intercept { get; set; } = _ => null;

    public int CustomerCount => _customers.Count;
    public int SubscriptionCount => _subscriptions.Count;

    public void CancelAll() => _subscriptions.ForEach(s => s["state"] = "canceled");

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        lock (_sync)
        {
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add((request.Method, path, request.Headers.Authorization?.ToString(), body));
            var response = Handle(request, path, body);
            response = Intercept(request) ?? response;
            response.RequestMessage = request;
            return response;
        }
    }

    private HttpResponseMessage Handle(HttpRequestMessage request, string path, JsonNode? body)
    {
        if (!path.StartsWith(BASE_PATH + "/"))
        {
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        var reference = HttpUtility.ParseQueryString(request.RequestUri!.Query)["reference"];
        switch (request.Method.Method + " " + path[BASE_PATH.Length..])
        {
            case "GET /site.json":
                return Json(new JsonObject { ["site"] = new JsonObject { ["currency"] = "EUR" } });
            case $"GET /product_families/handle:{FAMILY}/products.json":
                return Json(new JsonArray(
                    Wrap("product", Product("gold", 12345, requireCard: false)),
                    Wrap("product", Product("card-only", 500, requireCard: true)),
                    Wrap("product", Product(null, 100, requireCard: false))));
            case "GET /customers/lookup.json":
                return Lookup("customer", _customers, reference);
            case "GET /subscriptions/lookup.json":
                return Lookup("subscription", _subscriptions, reference);
            case "POST /customers.json":
                return Create("customer", _customers, body!["customer"]!.DeepClone().AsObject());
            case "POST /subscriptions.json":
                var subscription = body!["subscription"]!.DeepClone().AsObject();
                if ((string?)subscription["payment_collection_method"] != "remittance")
                {
                    return Errors("No payment method was on file for the $123.45 balance");
                }
                subscription["state"] = "active";
                subscription["product"] = Product((string)subscription["product_handle"]!, 12345, requireCard: false);
                subscription["product_price_in_cents"] = 9900;
                subscription["currency"] = "EUR";
                subscription["created_at"] = "2030-01-31T10:00:00+05:00";
                subscription["next_assessment_at"] = "2030-02-28T10:00:00+05:00";
                subscription["current_period_ends_at"] = "2030-02-28T10:00:00+05:00";
                return Create("subscription", _subscriptions, subscription);
            case var other when other.StartsWith("GET /customers/") && other.EndsWith("/subscriptions.json"):
                var customerId = long.Parse(other.Split('/')[2]);
                return Json(new JsonArray(_subscriptions.Where(s => (long)s["customer_id"]! == customerId)
                    .Select(s => (JsonNode)Wrap("subscription", s)).ToArray()));
            default:
                return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private static HttpResponseMessage Lookup(string kind, List<JsonObject> resources, string? reference)
    {
        var match = resources.FirstOrDefault(r => (string?)r["reference"] == reference);
        return match is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Json(Wrap(kind, match));
    }

    private static HttpResponseMessage Create(string kind, List<JsonObject> resources, JsonObject resource)
    {
        if (resources.Any(r => (string?)r["reference"] == (string?)resource["reference"]))
        {
            return Errors("Reference: must be unique - that value has been taken.");
        }
        resource["id"] = 1000L + resources.Count;
        resources.Add(resource);
        return Json(Wrap(kind, resource), HttpStatusCode.Created);
    }

    private static JsonObject Product(string? handle, long cents, bool requireCard) => new()
    {
        ["id"] = 1,
        ["handle"] = handle,
        ["name"] = $"Plan {handle}",
        ["price_in_cents"] = cents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["trial_interval"] = null,
        ["trial_interval_unit"] = "month",
        ["require_credit_card"] = requireCard,
        ["archived_at"] = null
    };

    private static JsonObject Wrap(string kind, JsonObject resource) => new() { [kind] = resource.DeepClone() };

    public static HttpResponseMessage Errors(string error, HttpStatusCode status = HttpStatusCode.UnprocessableEntity) =>
        Json(new JsonObject { ["errors"] = new JsonArray(error) }, status);

    private static HttpResponseMessage Json(JsonNode content, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(content.ToJsonString(), Encoding.UTF8, "application/json") };
}
