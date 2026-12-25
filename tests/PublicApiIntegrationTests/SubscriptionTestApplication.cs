using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;

namespace PublicApiIntegrationTests;

// A separate host and database per test; the real authentication endpoint and JWT validation remain enabled.
internal sealed class SubscriptionTestApplication : WebApplicationFactory<Program>
{
    public const string ApiKey = "subscription-test-maxio-key-do-not-expose";
    public const string Subdomain = "subscription-test";
    public const string FamilyHandle = "family";
    private readonly string _databaseSuffix = Guid.NewGuid().ToString("N");

    public MaxioStub Maxio { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["UseOnlyInMemoryDatabase"] = "true",
            ["Maxio:ApiKey"] = ApiKey,
            ["Maxio:Subdomain"] = Subdomain,
            ["Maxio:ProductFamilyHandle"] = FamilyHandle
        }));

        builder.ConfigureServices(services =>
        {
            services.RemoveAll<DbContextOptions<CatalogContext>>();
            services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
            services.AddDbContext<CatalogContext>(options => options.UseInMemoryDatabase("SubscriptionCatalog-" + _databaseSuffix));
            services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase("SubscriptionIdentity-" + _databaseSuffix));

            // Post-configuration wins over the production named-client handler registration. Guard
            // all factory-created clients so an unexpected name cannot make an external request.
            services.AddHttpClient();
            services.PostConfigureAll<HttpClientFactoryOptions>(options =>
                options.HttpMessageHandlerBuilderActions.Add(http =>
                    http.PrimaryHandler = new MaxioStubHandler(Maxio, http.Name ?? "")));
        });
    }
}

internal sealed class MaxioStubHandler : HttpMessageHandler
{
    private readonly MaxioStub _stub;
    private readonly string _clientName;

    public MaxioStubHandler(MaxioStub stub, string clientName)
    {
        _stub = stub;
        _clientName = clientName;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => _stub.SendAsync(_clientName, request, cancellationToken);
}

// Models the official Maxio envelopes and retains state across requests within one test.
internal sealed class MaxioStub
{
    public const string NextBillingDate = "2030-01-15T12:00:00Z";
    private readonly object _gate = new();
    private readonly List<string> _requests = new();
    private readonly List<int> _subscriptionIds = new();
    private readonly Dictionary<int, string> _subscriptionReferences = new();
    private readonly Dictionary<int, string> _collectionMethods = new();
    private readonly HashSet<string> _tokens = new();
    private string? _reference;
    private string? _firstName;
    private string? _lastName;
    private string? _email;

    public string[] Requests { get { lock (_gate) return _requests.ToArray(); } }
    public int[] SubscriptionIds { get { lock (_gate) return _subscriptionIds.ToArray(); } }
    public bool ReturnSensitiveFailure { get; set; }
    public bool ProductArchived { get; set; }
    public bool Productless { get; set; }
    public string SubscriptionState { get; set; } = "active";
    public string? LastAuthorization { get; private set; }
    public string? LastHost { get; private set; }

    public async Task<HttpResponseMessage> SendAsync(string clientName, HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_gate)
        {
            _requests.Add($"{clientName} {request.Method} {path}");
            if (clientName != "Maxio") return Json(HttpStatusCode.BadGateway, new { error = "Unexpected HTTP client name" });
            LastHost = uri.Host;
            if (path.StartsWith("/proxy-prefix/", StringComparison.Ordinal)) path = path["/proxy-prefix".Length..];
            LastAuthorization = request.Headers.Authorization?.ToString();
            if (ReturnSensitiveFailure)
                return Json(HttpStatusCode.BadGateway, new { error = "Provider error: " + SubscriptionTestApplication.ApiKey + " " + LastAuthorization });

            if (request.Method == HttpMethod.Get && path == "/site.json")
                return Json(HttpStatusCode.OK, new { site = new { currency = "USD", relationship_invoicing_enabled = true } });

            if (request.Method == HttpMethod.Get && path == "/product_families/handle:family/products.json")
                return Json(HttpStatusCode.OK, ProductArchived ? Array.Empty<object>() : new object[] { new { product = Product() } });

            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                var query = QueryHelpers.ParseQuery(uri.Query);
                var reference = query.TryGetValue("reference", out var values) ? values.ToString() : null;
                if (_reference == null || reference != _reference)
                    return Json(HttpStatusCode.NotFound, new { error = "Customer not found" });
                return Json(HttpStatusCode.OK, new { customer = Customer() });
            }

            if (request.Method == HttpMethod.Post && path == "/customers.json")
            {
                using var doc = JsonDocument.Parse(body ?? "{}");
                var token = StringProperty(doc.RootElement, "uniqueness_token");
                if (string.IsNullOrWhiteSpace(token)) return Json(HttpStatusCode.BadRequest, new { error = "Missing uniqueness token" });
                if (!_tokens.Add(token)) return Json(HttpStatusCode.Conflict, new { errors = new[] { "Duplicate submission" } });
                if (!doc.RootElement.TryGetProperty("customer", out var customer))
                    return Json(HttpStatusCode.BadRequest, new { error = "Missing customer envelope" });
                var reference = StringProperty(customer, "reference");
                if (string.IsNullOrWhiteSpace(reference) || string.IsNullOrWhiteSpace(StringProperty(customer, "first_name")) ||
                    string.IsNullOrWhiteSpace(StringProperty(customer, "last_name")))
                    return Json(HttpStatusCode.UnprocessableEntity, new { error = "Missing customer fields" });
                if (_reference != null)
                    return Json(HttpStatusCode.UnprocessableEntity, new { errors = new[] { "Reference: must be unique" } });
                _reference = reference;
                _firstName = StringProperty(customer, "first_name");
                _lastName = StringProperty(customer, "last_name");
                _email = StringProperty(customer, "email");
                return Json(HttpStatusCode.Created, new { customer = Customer() });
            }

            if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
            {
                var query = QueryHelpers.ParseQuery(uri.Query);
                var reference = query.TryGetValue("reference", out var values) ? values.ToString() : null;
                var match = _subscriptionReferences.FirstOrDefault(pair => pair.Value == reference);
                return match.Value == null
                    ? Json(HttpStatusCode.NotFound, new { error = "Subscription not found" })
                    : Json(HttpStatusCode.OK, new { subscription = Subscription(match.Key) });
            }

            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                using var doc = JsonDocument.Parse(body ?? "{}");
                var token = StringProperty(doc.RootElement, "uniqueness_token");
                if (string.IsNullOrWhiteSpace(token)) return Json(HttpStatusCode.BadRequest, new { error = "Missing uniqueness token" });
                if (!_tokens.Add(token)) return Json(HttpStatusCode.Conflict, new { errors = new[] { "Duplicate submission" } });
                if (!doc.RootElement.TryGetProperty("subscription", out var subscription))
                    return Json(HttpStatusCode.BadRequest, new { error = "Missing subscription envelope" });
                var handle = StringProperty(subscription, "product_handle");
                var productId = IntProperty(subscription, "product_id");
                var customerId = IntProperty(subscription, "customer_id");
                var customerReference = StringProperty(subscription, "customer_reference");
                if ((handle != "basic" && productId != 1) || _reference == null ||
                    (customerId != 1 && customerReference != _reference))
                    return Json(HttpStatusCode.UnprocessableEntity, new { error = "Invalid product or customer" });
                var reference = StringProperty(subscription, "reference");
                if (reference != null && _subscriptionReferences.ContainsValue(reference))
                    return Json(HttpStatusCode.UnprocessableEntity, new { errors = new[] { "Reference: must be unique" } });
                var id = 100 + _subscriptionIds.Count;
                _subscriptionIds.Add(id);
                if (reference != null) _subscriptionReferences.Add(id, reference);
                _collectionMethods[id] = StringProperty(subscription, "payment_collection_method") ?? "remittance";
                return Json(HttpStatusCode.Created, new { subscription = Subscription(id) });
            }

            if (request.Method == HttpMethod.Get && path == "/customers/1/subscriptions.json" && _reference != null)
                return Json(HttpStatusCode.OK, _subscriptionIds.Select(id => new { subscription = Subscription(id) }).ToArray());

            return Json(HttpStatusCode.BadGateway, new { error = "Unexpected Maxio request" });
        }
    }

    private static object Product() => new { id = 1, handle = "basic", name = "Basic", price_in_cents = 2900, interval = 1, interval_unit = "month" };
    private object Customer() => new { id = 1, reference = _reference, first_name = _firstName, last_name = _lastName, email = _email };
    private object Subscription(int id) => new
    {
        id, customer_id = 1, state = SubscriptionState, customer = Customer(), product = Productless ? null : Product(),
        reference = _subscriptionReferences.TryGetValue(id, out var reference) ? reference : null,
        product_price_in_cents = 2900, currency = "USD", payment_collection_method = _collectionMethods[id],
        current_period_ends_at = NextBillingDate, next_assessment_at = NextBillingDate, next_billing_at = NextBillingDate
    };
    private static string? StringProperty(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static int? IntProperty(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;
    private static HttpResponseMessage Json(HttpStatusCode status, object value) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
    };
}
