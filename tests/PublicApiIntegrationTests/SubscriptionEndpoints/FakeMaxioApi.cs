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
/// In-memory stand-in for the Maxio Advanced Billing API, limited to the operations the
/// integration uses and shaped after maxio-spec/maxio/openapi.yaml (paths, payload
/// envelopes, status codes, Basic auth, unique customer/subscription references).
/// </summary>
public sealed class FakeMaxioApi
{
    public const string ApiKey = "test-api-key";
    public const string BaseUrl = "https://maxio.test";
    public const string ProductFamilyHandle = "test-family";

    private readonly object _sync = new();
    private long _nextId = 5000;

    public List<JsonObject> Products { get; } = new()
    {
        Product(101, "basic-plan", "Basic Plan", 2900),
        Product(102, "eshop-pro", "Pro Plan", 29900),
        Product(103, "card-only", "Card Only", 900, requireCreditCard: true),
        Product(104, "retired-plan", "Retired", 100, archived: true)
    };

    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();
    public List<string> Requests { get; } = new();

    /// <summary>When set, every request is answered with this status (an outage).</summary>
    public HttpStatusCode? FailWith { get; set; }

    /// <summary>Product handles whose signups Maxio refuses with 422.</summary>
    public HashSet<string> RejectedProducts { get; } = new();

    public TimeSpan WriteDelay { get; set; } = TimeSpan.Zero;

    public HttpMessageHandler CreateHandler() => new Handler(this);

    public static JsonObject Product(long id, string handle, string name, long priceInCents, bool requireCreditCard = false, bool archived = false)
    {
        return new JsonObject
        {
            ["id"] = id,
            ["name"] = name,
            ["handle"] = handle,
            ["description"] = $"{name} description",
            ["price_in_cents"] = priceInCents,
            ["interval"] = 1,
            ["interval_unit"] = "month",
            ["initial_charge_in_cents"] = null,
            ["trial_price_in_cents"] = null,
            ["trial_interval"] = null,
            ["trial_interval_unit"] = null,
            ["archived_at"] = archived ? "2026-01-01T00:00:00Z" : null,
            ["require_credit_card"] = requireCreditCard,
            ["product_family"] = new JsonObject { ["id"] = 1, ["name"] = "Test Family", ["handle"] = ProductFamilyHandle }
        };
    }

    private async Task<HttpResponseMessage> HandleAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_sync)
        {
            Requests.Add($"{request.Method} {path}");
        }

        if (FailWith is { } failure)
        {
            return new HttpResponseMessage(failure) { Content = new StringContent("<html>unavailable</html>", Encoding.UTF8, "text/html") };
        }

        var expectedAuthorization = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ApiKey}:x"));
        if (request.Headers.Authorization?.ToString() != expectedAuthorization)
        {
            return new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("HTTP Basic: Access denied.") };
        }

        if (request.Method == HttpMethod.Post)
        {
            await Task.Delay(WriteDelay, cancellationToken);
        }

        lock (_sync)
        {
            if (request.Method == HttpMethod.Get && path == "/site.json")
            {
                return Json(HttpStatusCode.OK, new JsonObject { ["site"] = new JsonObject { ["id"] = 1, ["subdomain"] = "test", ["currency"] = "USD" } });
            }

            if (request.Method == HttpMethod.Get && path == $"/product_families/handle:{ProductFamilyHandle}/products.json")
            {
                var page = int.Parse(query["page"] ?? "1");
                var perPage = int.Parse(query["per_page"] ?? "20");
                var items = Products.Where(p => p["archived_at"] is null)
                    .Skip((page - 1) * perPage).Take(perPage)
                    .Select(p => (JsonNode)new JsonObject { ["product"] = p.DeepClone() }).ToArray();
                return Json(HttpStatusCode.OK, new JsonArray(items));
            }

            if (request.Method == HttpMethod.Get && path.StartsWith("/product_families/", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                var customer = Customers.FirstOrDefault(c => SameReference(c, query["reference"]));
                return customer is null
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : Json(HttpStatusCode.OK, new JsonObject { ["customer"] = customer.DeepClone() });
            }

            if (request.Method == HttpMethod.Post && path == "/customers.json")
            {
                var input = JsonNode.Parse(body!)!["customer"]!.AsObject();
                var errors = new List<string>();
                if (string.IsNullOrWhiteSpace((string?)input["first_name"])) errors.Add("First name: cannot be blank.");
                if (string.IsNullOrWhiteSpace((string?)input["last_name"])) errors.Add("Last name: cannot be blank.");
                if (string.IsNullOrWhiteSpace((string?)input["email"])) errors.Add("Email address: cannot be blank.");
                if (Customers.Any(c => SameReference(c, (string?)input["reference"]))) errors.Add("Reference: must be unique - that value has been taken.");
                if (errors.Count > 0)
                {
                    return Errors(errors);
                }

                var customer = input.DeepClone().AsObject();
                customer["id"] = _nextId++;
                Customers.Add(customer);
                // The live API answers 201 here although the OpenAPI document says 200.
                return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = customer.DeepClone() });
            }

            var segments = path.Trim('/').Split('/');
            if (request.Method == HttpMethod.Get && segments.Length == 3 && segments[0] == "customers" && segments[2] == "subscriptions.json")
            {
                var customerId = long.Parse(segments[1]);
                if (Customers.All(c => (long)c["id"]! != customerId))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                var items = Subscriptions.Where(s => (long)s["customer"]!["id"]! == customerId)
                    .Select(s => (JsonNode)new JsonObject { ["subscription"] = s.DeepClone() }).ToArray();
                return Json(HttpStatusCode.OK, new JsonArray(items));
            }

            if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
            {
                var subscription = Subscriptions.FirstOrDefault(s => SameReference(s, query["reference"]));
                return subscription is null
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = subscription.DeepClone() });
            }

            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                var input = JsonNode.Parse(body!)!["subscription"]!.AsObject();
                var handle = (string?)input["product_handle"];
                var product = Products.FirstOrDefault(p => (string?)p["handle"] == handle && p["archived_at"] is null);
                if (product is null)
                {
                    return Errors(new[] { $"Product with API Handle '{handle}' does not exist for this site." });
                }

                var customer = Customers.FirstOrDefault(c => (long)c["id"]! == (long?)input["customer_id"]);
                if (customer is null)
                {
                    return Errors(new[] { "A Customer must be specified for the subscription to be valid." });
                }

                if (Subscriptions.Any(s => SameReference(s, (string?)input["reference"])))
                {
                    return Errors(new[] { "Reference: must be unique - that value has been taken." });
                }

                if (RejectedProducts.Contains(handle!) || (string?)input["payment_collection_method"] != "remittance")
                {
                    return Errors(new[] { "No payment method was on file for the $29.00 balance" });
                }

                var subscription = new JsonObject
                {
                    ["id"] = _nextId++,
                    ["state"] = "active",
                    ["product_price_in_cents"] = (long)product["price_in_cents"]!,
                    ["current_period_started_at"] = "2026-12-23T20:47:35+05:00",
                    ["current_period_ends_at"] = "2027-01-23T20:47:35+05:00",
                    ["next_assessment_at"] = "2027-01-23T20:47:35+05:00",
                    ["activated_at"] = "2026-12-23T20:47:37+05:00",
                    ["created_at"] = DateTimeOffset.UtcNow.ToString("O"),
                    ["canceled_at"] = null,
                    ["reference"] = (string?)input["reference"],
                    ["currency"] = "USD",
                    ["payment_collection_method"] = (string?)input["payment_collection_method"],
                    ["customer"] = customer.DeepClone(),
                    ["product"] = product.DeepClone()
                };
                Subscriptions.Add(subscription);
                return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = subscription.DeepClone() });
            }
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static bool SameReference(JsonObject entity, string? reference)
    {
        return string.Equals((string?)entity["reference"], reference, StringComparison.OrdinalIgnoreCase);
    }

    private static HttpResponseMessage Errors(IEnumerable<string> errors)
    {
        return Json(HttpStatusCode.UnprocessableEntity,
            new JsonObject { ["errors"] = new JsonArray(errors.Select(e => (JsonNode)JsonValue.Create(e)!).ToArray()) });
    }

    private static HttpResponseMessage Json(HttpStatusCode statusCode, JsonNode payload)
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(payload.ToJsonString(new JsonSerializerOptions()), Encoding.UTF8, "application/json")
        };
    }

    private sealed class Handler : HttpMessageHandler
    {
        private readonly FakeMaxioApi _api;

        public Handler(FakeMaxioApi api)
        {
            _api = api;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return _api.HandleAsync(request, cancellationToken);
        }
    }
}
