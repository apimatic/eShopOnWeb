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
/// In-memory stand-in for the Maxio API. Status codes, error bodies, unique references, pagination and
/// the brief "pending" state reproduce what the sandbox was observed to do.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    private readonly object _lock = new();
    private readonly List<JsonObject> _products = new();
    private long _nextId = 1000;

    public const string FamilyHandle = "test-family";

    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();
    public List<HttpRequestMessage> Requests { get; } = new();

    /// <summary>Returns a response to short-circuit a request, or null to let it through.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Intercept { get; set; }

    /// <summary>Applies the next subscription create but fails the response, as a broken connection would.</summary>
    public bool LoseNextSubscriptionResponse { get; set; }

    public TimeSpan CreationTime { get; set; } = TimeSpan.Zero;

    public bool RelationshipInvoicing { get; set; } = true;

    public void AddProduct(string handle, long priceInCents, bool requireCreditCard = false) => _products.Add(new JsonObject
    {
        ["id"] = _nextId++,
        ["name"] = $"{handle} name",
        ["handle"] = handle,
        ["description"] = null,
        ["price_in_cents"] = priceInCents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["initial_charge_in_cents"] = null,
        ["trial_interval"] = null,
        ["require_credit_card"] = requireCreditCard,
        ["archived_at"] = null
    });

    public int Count(HttpMethod method, string path)
    {
        lock (_lock)
        {
            return Requests.Count(r => r.Method == method && r.RequestUri!.AbsolutePath.EndsWith(path));
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        await Task.Yield();

        JsonObject created;
        lock (_lock)
        {
            Requests.Add(request);
            if (Intercept?.Invoke(request) is { } intercepted)
            {
                return intercepted;
            }

            var path = request.RequestUri!.AbsolutePath;
            var query = HttpUtility.ParseQueryString(request.RequestUri.Query);

            if (request.Method == HttpMethod.Get)
            {
                return path switch
                {
                    "/site.json" => Json(new JsonObject
                    {
                        ["site"] = new JsonObject { ["currency"] = "USD", ["relationship_invoicing_enabled"] = RelationshipInvoicing }
                    }),
                    $"/product_families/handle:{FamilyHandle}/products.json" => Page("product", _products, query),
                    "/customers/lookup.json" => Customers.FirstOrDefault(c => Same(c["reference"], query["reference"])) is { } customer
                        ? Json(Wrap("customer", customer))
                        : new HttpResponseMessage(HttpStatusCode.NotFound),
                    _ when path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json") =>
                        Page("subscription", Subscriptions.Where(s => path == $"/customers/{s["customer_id"]}/subscriptions.json"), query),
                    _ => new HttpResponseMessage(HttpStatusCode.NotFound)
                };
            }

            var isCustomer = path == "/customers.json";
            var store = isCustomer ? Customers : Subscriptions;
            var input = (JsonObject)body![isCustomer ? "customer" : "subscription"]!;
            if (store.Any(e => Same(e["reference"], (string?)input["reference"])))
            {
                return Rejection("Reference: must be unique - that value has been taken.");
            }

            created = (JsonObject)input.DeepClone();
            created["id"] = _nextId++;
            store.Add(created);
            if (isCustomer)
            {
                return Json(Wrap("customer", created), HttpStatusCode.Created);
            }

            var product = _products.Single(p => Same(p["handle"], (string?)input["product_handle"]));
            created["state"] = "pending";
            created["product"] = product.DeepClone();
            created["product_price_in_cents"] = (long)product["price_in_cents"]!;
            created["currency"] = "USD";
            created["cancel_at_end_of_period"] = false;
            created["created_at"] = "2026-01-01T05:00:00+05:00";
        }

        await Task.Delay(CreationTime, cancellationToken);

        lock (_lock)
        {
            created["state"] = "active";
            created["next_assessment_at"] = "2026-02-01T05:00:00+05:00";
            created["current_period_ends_at"] = "2026-02-01T05:00:00+05:00";
            if (LoseNextSubscriptionResponse)
            {
                LoseNextSubscriptionResponse = false;
                throw new HttpRequestException("Connection reset");
            }
            return Json(Wrap("subscription", created), HttpStatusCode.Created);
        }
    }

    public static HttpResponseMessage Rejection(string error) =>
        Json(new JsonObject { ["errors"] = new JsonArray(error) }, HttpStatusCode.UnprocessableEntity);

    private static bool Same(JsonNode? value, string? other) =>
        string.Equals((string?)value, other, StringComparison.OrdinalIgnoreCase);

    private static JsonObject Wrap(string name, JsonObject entity) => new() { [name] = entity.DeepClone() };

    private static HttpResponseMessage Page(string name, IEnumerable<JsonObject> entities, System.Collections.Specialized.NameValueCollection query)
    {
        var page = int.Parse(query["page"] ?? "1");
        var perPage = Math.Min(int.Parse(query["per_page"] ?? "20"), 200);
        return Json(new JsonArray(entities.Skip((page - 1) * perPage).Take(perPage).Select(e => (JsonNode)Wrap(name, e)).ToArray()));
    }

    private static HttpResponseMessage Json(JsonNode body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
}
