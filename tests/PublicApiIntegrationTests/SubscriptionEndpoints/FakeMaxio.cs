using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// An in-memory stand-in for a Maxio Advanced Billing site, plugged in as the HTTP handler of the
/// Maxio client. It implements the six endpoints the application calls, with the behaviour observed
/// on a real site: Basic authentication, 404 for failed lookups, and 422 with an <c>errors</c> array
/// for rejected writes - including Maxio's rule that customer and subscription references are unique.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    public const string ApiKey = "fake-maxio-api-key";
    public const string BaseUrl = "http://maxio.test/";
    public const string ProductFamilyHandle = "test-family";

    private const string DuplicateReference = "Reference: must be unique - that value has been taken.";

    private readonly object _gate = new();
    private readonly List<Product> _products = new()
    {
        new Product(7001, "pro", "Pro Plan", 29900),
        new Product(7002, "basic", "Basic Plan", 2900)
    };
    private readonly List<Customer> _customers = new();
    private readonly List<Subscription> _subscriptions = new();
    private int _nextId = 1000;

    public IReadOnlyList<Customer> Customers { get { lock (_gate) { return _customers.ToList(); } } }
    public IReadOnlyList<Subscription> Subscriptions { get { lock (_gate) { return _subscriptions.ToList(); } } }

    /// <summary>Number of requests received, by "METHOD /path".</summary>
    public Dictionary<string, int> Calls { get; } = new();

    /// <summary>When set, every request is answered with this status instead of being processed.</summary>
    public HttpStatusCode? Outage { get; set; }

    /// <summary>When set, signups are refused with this reason (HTTP 422).</summary>
    public string? RejectSignupsWith { get; set; }

    /// <summary>
    /// When true, the next signup is processed but answered with HTTP 500 - a write whose response
    /// was lost.
    /// </summary>
    public bool LoseNextSignupResponse { get; set; }

    public void Cancel(long subscriptionId)
    {
        lock (_gate)
        {
            _subscriptions.Single(s => s.Id == subscriptionId).State = "canceled";
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);

        // Give concurrent callers a chance to interleave, as they would over a network.
        await Task.Delay(10, cancellationToken);

        lock (_gate)
        {
            var path = request.RequestUri!.AbsolutePath;
            var route = $"{request.Method} {path}";
            Calls[route] = Calls.GetValueOrDefault(route) + 1;

            var expectedCredentials = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(ApiKey + ":x"));
            if (request.Headers.Authorization?.ToString() != expectedCredentials)
            {
                return Text(HttpStatusCode.Unauthorized, "HTTP Basic: Access denied.");
            }

            if (Outage is { } outage)
            {
                return Text(outage, string.Empty);
            }

            var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
            var segments = path.Trim('/').Split('/');

            return (request.Method.Method, segments) switch
            {
                ("GET", ["product_families", var family, "products.json"]) => ListProducts(family),
                ("GET", ["customers", "lookup.json"]) => LookupCustomer(query["reference"]),
                ("POST", ["customers.json"]) => CreateCustomer(JsonNode.Parse(body!)!["customer"]!),
                ("GET", ["customers", var id, "subscriptions.json"]) => ListCustomerSubscriptions(long.Parse(id, CultureInfo.InvariantCulture)),
                ("GET", ["subscriptions", "lookup.json"]) => LookupSubscription(query["reference"]),
                ("POST", ["subscriptions.json"]) => CreateSubscription(JsonNode.Parse(body!)!["subscription"]!),
                _ => Text(HttpStatusCode.NotFound, string.Empty)
            };
        }
    }

    protected override void Dispose(bool disposing)
    {
        // Owned by the test, not by the HTTP client factory that borrows it.
    }

    private HttpResponseMessage ListProducts(string family)
    {
        if (Uri.UnescapeDataString(family) != "handle:" + ProductFamilyHandle)
        {
            return Text(HttpStatusCode.NotFound, string.Empty);
        }

        return Json(HttpStatusCode.OK, new JsonArray(_products.Select(p => (JsonNode)new JsonObject { ["product"] = ProductJson(p) }).ToArray()));
    }

    private HttpResponseMessage LookupCustomer(string? reference)
    {
        var customer = _customers.FirstOrDefault(c => c.Reference == reference);
        return customer is null
            ? Text(HttpStatusCode.NotFound, string.Empty)
            : Json(HttpStatusCode.OK, new JsonObject { ["customer"] = CustomerJson(customer) });
    }

    private HttpResponseMessage CreateCustomer(JsonNode input)
    {
        var reference = (string?)input["reference"];
        if (_customers.Any(c => c.Reference == reference))
        {
            return Errors(DuplicateReference);
        }

        var customer = new Customer(_nextId++, reference, (string?)input["email"], (string?)input["first_name"], (string?)input["last_name"]);
        _customers.Add(customer);
        return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = CustomerJson(customer) });
    }

    private HttpResponseMessage ListCustomerSubscriptions(long customerId)
    {
        if (_customers.All(c => c.Id != customerId))
        {
            return Text(HttpStatusCode.NotFound, string.Empty);
        }

        return Json(HttpStatusCode.OK, new JsonArray(_subscriptions
            .Where(s => s.Customer.Id == customerId)
            .Select(s => (JsonNode)new JsonObject { ["subscription"] = SubscriptionJson(s) })
            .ToArray()));
    }

    private HttpResponseMessage LookupSubscription(string? reference)
    {
        var subscription = _subscriptions.FirstOrDefault(s => s.Reference == reference);
        return subscription is null
            ? Text(HttpStatusCode.NotFound, string.Empty)
            : Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = SubscriptionJson(subscription) });
    }

    private HttpResponseMessage CreateSubscription(JsonNode input)
    {
        var handle = (string?)input["product_handle"];
        var product = _products.FirstOrDefault(p => p.Handle == handle);
        if (product is null)
        {
            return Errors($"Product with API Handle '{handle}' does not exist for this site.");
        }

        var customer = _customers.FirstOrDefault(c => c.Id == (long?)input["customer_id"]);
        if (customer is null)
        {
            return Errors("A Customer must be specified for the subscription to be valid.");
        }

        if (RejectSignupsWith is not null)
        {
            return Errors(RejectSignupsWith);
        }

        var reference = (string?)input["reference"];
        if (reference is not null && _subscriptions.Any(s => s.Reference == reference))
        {
            return Errors(DuplicateReference);
        }

        var createdAt = new DateTimeOffset(2026, 12, 23, 20, 47, 4, TimeSpan.FromHours(5));
        var subscription = new Subscription(_nextId++, reference, customer, product, (string?)input["payment_collection_method"], createdAt)
        {
            State = "active"
        };
        _subscriptions.Add(subscription);

        if (LoseNextSignupResponse)
        {
            LoseNextSignupResponse = false;
            return Text(HttpStatusCode.InternalServerError, string.Empty);
        }

        return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = SubscriptionJson(subscription) });
    }

    private static JsonObject ProductJson(Product product) => new()
    {
        ["id"] = product.Id,
        ["name"] = product.Name,
        ["handle"] = product.Handle,
        ["description"] = null,
        ["price_in_cents"] = product.PriceInCents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["initial_charge_in_cents"] = null,
        ["trial_price_in_cents"] = null,
        ["trial_interval"] = null,
        ["trial_interval_unit"] = null,
        ["archived_at"] = null,
        ["require_credit_card"] = false,
        ["product_family"] = new JsonObject { ["id"] = 1, ["handle"] = ProductFamilyHandle }
    };

    private static JsonObject CustomerJson(Customer customer) => new()
    {
        ["id"] = customer.Id,
        ["first_name"] = customer.FirstName,
        ["last_name"] = customer.LastName,
        ["email"] = customer.Email,
        ["reference"] = customer.Reference
    };

    private static JsonObject SubscriptionJson(Subscription subscription) => new()
    {
        ["id"] = subscription.Id,
        ["state"] = subscription.State,
        ["reference"] = subscription.Reference,
        ["currency"] = "USD",
        ["product_price_in_cents"] = subscription.Product.PriceInCents,
        ["payment_collection_method"] = subscription.PaymentCollectionMethod,
        ["created_at"] = Timestamp(subscription.CreatedAt),
        ["activated_at"] = Timestamp(subscription.CreatedAt),
        ["current_period_started_at"] = Timestamp(subscription.CreatedAt),
        ["current_period_ends_at"] = Timestamp(subscription.CreatedAt.AddMonths(1)),
        ["next_assessment_at"] = Timestamp(subscription.CreatedAt.AddMonths(1)),
        ["canceled_at"] = null,
        ["customer"] = CustomerJson(subscription.Customer),
        ["product"] = ProductJson(subscription.Product)
    };

    // Maxio's timestamp format, e.g. 2026-12-23T20:47:04+05:00.
    private static string Timestamp(DateTimeOffset value) => value.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    private static HttpResponseMessage Errors(params string[] errors)
    {
        return Json(HttpStatusCode.UnprocessableEntity,
            new JsonObject { ["errors"] = new JsonArray(errors.Select(e => (JsonNode)JsonValue.Create(e)!).ToArray()) });
    }

    private static HttpResponseMessage Json(HttpStatusCode statusCode, JsonNode body)
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
        };
    }

    private static HttpResponseMessage Text(HttpStatusCode statusCode, string body)
    {
        return new HttpResponseMessage(statusCode) { Content = new StringContent(body, Encoding.UTF8, "text/plain") };
    }

    public sealed record Product(long Id, string Handle, string Name, long PriceInCents);

    public sealed record Customer(long Id, string? Reference, string? Email, string? FirstName, string? LastName);

    public sealed record Subscription(long Id, string? Reference, Customer Customer, Product Product, string? PaymentCollectionMethod, DateTimeOffset CreatedAt)
    {
        public string State { get; set; } = "active";
    }
}
