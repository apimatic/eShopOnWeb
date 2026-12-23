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

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// In-memory stand-in for the slice of the Maxio Advanced Billing API the integration uses, plugged
/// in as the HTTP handler of the Maxio client so tests never touch the network. It mirrors the
/// behaviour observed on a sandbox site: 404 on lookup misses, 201 on creates, and 422 with an
/// <c>errors</c> array when a customer or subscription reference is already taken.
/// </summary>
public sealed class FakeMaxioServer : HttpMessageHandler
{
    public const string ApiKey = "fake-api-key";
    public const string BaseUrl = "https://fake-maxio.test/root";
    public const string ProductFamilyHandle = "fake-family";

    private readonly object _gate = new();
    private readonly List<JsonObject> _products = new();
    private readonly List<JsonObject> _customers = new();
    private readonly List<JsonObject> _subscriptions = new();
    private readonly List<string> _requests = new();
    private long _nextId = 1000;

    public FakeMaxioServer()
    {
        AddProduct("fake-pro", "Pro Plan", 29900);
        AddProduct("fake-basic", "Basic Plan", 2900);
        AddProduct("fake-card-only", "Card Only Plan", 500, requireCreditCard: true);
    }

    /// <summary>When set, <c>POST /subscriptions.json</c> answers with this instead of creating.</summary>
    public (HttpStatusCode StatusCode, string Body)? CreateSubscriptionFailure { get; set; }

    public IReadOnlyList<string> Requests
    {
        get { lock (_gate) { return _requests.ToList(); } }
    }

    public int CustomerCount
    {
        get { lock (_gate) { return _customers.Count; } }
    }

    public int SubscriptionCount
    {
        get { lock (_gate) { return _subscriptions.Count; } }
    }

    public int CountRequests(string method, string path) => Requests.Count(r => r == $"{method} {path}");

    public string? CustomerReference(int index)
    {
        lock (_gate) { return _customers[index]["reference"]!.GetValue<string>(); }
    }

    public void SetSubscriptionState(long subscriptionId, string state)
    {
        lock (_gate)
        {
            _subscriptions.Single(s => s["id"]!.GetValue<long>() == subscriptionId)["state"] = state;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        var prefix = new Uri(BaseUrl).AbsolutePath;
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);

        // Give concurrent requests a chance to interleave, as they would against the real API.
        await Task.Delay(15, cancellationToken);

        if (!uri.AbsoluteUri.StartsWith(BaseUrl + "/", StringComparison.Ordinal))
        {
            return Text(HttpStatusCode.BadGateway, $"Request did not use the configured base URL: {uri}");
        }

        var expectedAuthorization = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ApiKey}:x"));
        if (request.Headers.Authorization?.ToString() != expectedAuthorization)
        {
            return Text(HttpStatusCode.Unauthorized, "HTTP Basic: Access denied.");
        }

        var path = uri.AbsolutePath[prefix.Length..];
        var query = ParseQuery(uri.Query);
        var method = request.Method.Method;

        lock (_gate)
        {
            _requests.Add($"{method} {path}");

            if (method == "GET" && path == $"/product_families/handle:{ProductFamilyHandle}/products.json")
            {
                var page = query.TryGetValue("page", out var p) ? int.Parse(p) : 1;
                return Json(HttpStatusCode.OK, new JsonArray(
                    (page == 1 ? _products : new List<JsonObject>()).Select(Wrap("product")).ToArray()));
            }

            if (method == "GET" && path == "/site.json")
            {
                return Json(HttpStatusCode.OK, new JsonObject { ["site"] = new JsonObject { ["currency"] = "USD" } });
            }

            if (method == "GET" && path == "/customers/lookup.json")
            {
                var customer = FindByReference(_customers, query.GetValueOrDefault("reference"));
                return customer is null ? Text(HttpStatusCode.NotFound, "") : Json(HttpStatusCode.OK, Wrap("customer")(customer));
            }

            if (method == "POST" && path == "/customers.json")
            {
                var input = JsonNode.Parse(body!)!["customer"]!.AsObject();
                var reference = input["reference"]!.GetValue<string>();
                if (FindByReference(_customers, reference) is not null)
                {
                    return Errors("Reference: must be unique - that value has been taken.");
                }

                if (string.IsNullOrWhiteSpace(input["first_name"]?.GetValue<string>()) || string.IsNullOrWhiteSpace(input["last_name"]?.GetValue<string>()))
                {
                    return Errors("First name: cannot be blank.", "Last name: cannot be blank.");
                }

                var customer = new JsonObject
                {
                    ["id"] = _nextId++,
                    ["reference"] = reference,
                    ["email"] = input["email"]!.GetValue<string>(),
                    ["first_name"] = input["first_name"]!.GetValue<string>(),
                    ["last_name"] = input["last_name"]!.GetValue<string>()
                };
                _customers.Add(customer);
                return Json(HttpStatusCode.Created, Wrap("customer")(customer));
            }

            if (method == "GET" && path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json"))
            {
                var customerId = long.Parse(path.Split('/')[2]);
                var page = query.TryGetValue("page", out var p) ? int.Parse(p) : 1;
                var mine = _subscriptions.Where(s => s["customer"]!["id"]!.GetValue<long>() == customerId).ToList();
                return Json(HttpStatusCode.OK, new JsonArray(
                    (page == 1 ? mine : new List<JsonObject>()).Select(Wrap("subscription")).ToArray()));
            }

            if (method == "GET" && path == "/subscriptions/lookup.json")
            {
                var subscription = FindByReference(_subscriptions, query.GetValueOrDefault("reference"));
                return subscription is null ? Text(HttpStatusCode.NotFound, "") : Json(HttpStatusCode.OK, Wrap("subscription")(subscription));
            }

            if (method == "POST" && path == "/subscriptions.json")
            {
                if (CreateSubscriptionFailure is { } failure)
                {
                    return Text(failure.StatusCode, failure.Body);
                }

                var input = JsonNode.Parse(body!)!["subscription"]!.AsObject();
                var handle = input["product_handle"]!.GetValue<string>();
                var product = _products.FirstOrDefault(pr => pr["handle"]!.GetValue<string>() == handle);
                if (product is null)
                {
                    return Errors($"Product with API Handle '{handle}' does not exist for this site.");
                }

                var customerId = input["customer_id"]!.GetValue<long>();
                var customer = _customers.FirstOrDefault(c => c["id"]!.GetValue<long>() == customerId);
                if (customer is null)
                {
                    return Errors("A Customer must be specified for the subscription to be valid.");
                }

                var collectionMethod = input["payment_collection_method"]?.GetValue<string>() ?? "automatic";
                if (collectionMethod == "automatic")
                {
                    return Errors("No payment method was on file for the balance");
                }

                var reference = input["reference"]?.GetValue<string>();
                if (reference is not null && FindByReference(_subscriptions, reference) is not null)
                {
                    return Errors("Reference: must be unique - that value has been taken.");
                }

                var subscription = new JsonObject
                {
                    ["id"] = _nextId++,
                    ["state"] = "active",
                    ["reference"] = reference,
                    ["currency"] = "USD",
                    ["product_price_in_cents"] = product["price_in_cents"]!.GetValue<long>(),
                    ["balance_in_cents"] = product["price_in_cents"]!.GetValue<long>(),
                    ["payment_collection_method"] = collectionMethod,
                    ["current_period_started_at"] = "2026-12-23T15:38:43+05:00",
                    ["current_period_ends_at"] = "2027-01-23T15:38:43+05:00",
                    ["next_assessment_at"] = "2027-01-23T15:38:43+05:00",
                    ["activated_at"] = "2026-12-23T15:38:45+05:00",
                    ["created_at"] = "2026-12-23T15:38:43+05:00",
                    ["canceled_at"] = null,
                    ["customer"] = customer.DeepClone(),
                    ["product"] = product.DeepClone()
                };
                _subscriptions.Add(subscription);
                return Json(HttpStatusCode.Created, Wrap("subscription")(subscription));
            }
        }

        return Text(HttpStatusCode.NotFound, "");
    }

    private void AddProduct(string handle, string name, long priceInCents, bool requireCreditCard = false)
        => _products.Add(new JsonObject
        {
            ["id"] = _nextId++,
            ["name"] = name,
            ["handle"] = handle,
            ["description"] = null,
            ["price_in_cents"] = priceInCents,
            ["interval"] = 1,
            ["interval_unit"] = "month",
            ["archived_at"] = null,
            ["require_credit_card"] = requireCreditCard
        });

    // Maxio compares references case-insensitively.
    private static JsonObject? FindByReference(IEnumerable<JsonObject> items, string? reference)
        => items.FirstOrDefault(i => string.Equals(i["reference"]?.GetValue<string>(), reference, StringComparison.OrdinalIgnoreCase));

    private static Func<JsonObject, JsonNode> Wrap(string name) => item => new JsonObject { [name] = item.DeepClone() };

    private static Dictionary<string, string> ParseQuery(string query)
        => query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(kv => Uri.UnescapeDataString(kv[0]), kv => kv.Length > 1 ? Uri.UnescapeDataString(kv[1]) : "");

    private static HttpResponseMessage Errors(params string[] errors)
        => Json(HttpStatusCode.UnprocessableEntity, new JsonObject
        {
            ["errors"] = new JsonArray(errors.Select(e => (JsonNode)JsonValue.Create(e)!).ToArray())
        });

    private static HttpResponseMessage Json(HttpStatusCode statusCode, JsonNode node)
        => new(statusCode) { Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Text(HttpStatusCode statusCode, string body)
        => new(statusCode) { Content = new StringContent(body, Encoding.UTF8, "text/plain") };
}
