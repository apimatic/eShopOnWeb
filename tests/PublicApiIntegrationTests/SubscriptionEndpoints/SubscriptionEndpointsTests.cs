using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public sealed class SubscriptionEndpointsTests
{
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private FakeMaxioHandler _maxio = null!;

    [TestInitialize]
    public async Task Initialize()
    {
        _maxio = new FakeMaxioHandler();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) =>
            {
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["UseOnlyInMemoryDatabase"] = "true",
                    ["Maxio:ApiKey"] = "test-api-key",
                    ["Maxio:Subdomain"] = "test-site",
                    ["Maxio:ProductFamilyHandle"] = "test-family"
                });
            });

            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<MaxioAdvancedBillingClient>();
                var options = new MaxioAdvancedBillingClientOptions
                {
                    BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials
                    {
                        Username = "test-api-key",
                        Password = "x"
                    },
                    Environment = MaxioAdvancedBilling.Servers.ServerEnvironment.Us,
                    Timeout = TimeSpan.FromSeconds(5),
                    Retry = MaxioAdvancedBilling.Core.Configuration.RetryOptions.Disabled()
                };
                options.Server.Production.Us.Site = "test-site";
                services.AddSingleton(new MaxioAdvancedBillingClient(
                    new HttpClient(_maxio) { Timeout = Timeout.InfiniteTimeSpan },
                    options));
            });
        });

        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
        using (var scope = _factory.Services.CreateScope())
        {
            var identityDb = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
            identityDb.MaxioCustomerLinks.RemoveRange(identityDb.MaxioCustomerLinks);
            identityDb.MaxioSubscriptionClaims.RemoveRange(identityDb.MaxioSubscriptionClaims);
            await identityDb.SaveChangesAsync();
        }

        var authResponse = await _client.PostAsJsonAsync("/api/authenticate", new
        {
            Username = "demouser@microsoft.com",
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        Assert.AreEqual(HttpStatusCode.OK, authResponse.StatusCode);
        var auth = await authResponse.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsNotNull(auth);
        Assert.IsFalse(string.IsNullOrWhiteSpace(auth.Token));
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    [TestMethod]
    public async Task ShopperCanBrowseSubscribeAndSeeTheCurrentSubscription()
    {
        using var anonymousClient = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
        var anonymousResponse = await anonymousClient.GetAsync("/api/subscription-plans");

        var plansResponse = await _client.GetAsync("/api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.OK, plansResponse.StatusCode, await plansResponse.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode, await anonymousResponse.Content.ReadAsStringAsync());
        var plans = await plansResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual("eshop-pro", plans.GetProperty("plans")[0].GetProperty("productHandle").GetString());
        Assert.AreEqual(29900, plans.GetProperty("plans")[0].GetProperty("priceInCents").GetInt64());

        var first = await _client.PostAsJsonAsync("/api/subscriptions", new { ProductHandle = "eshop-pro" });
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        var firstBody = await first.Content.ReadFromJsonAsync<JsonElement>();
        var firstSubscription = firstBody.GetProperty("subscription");
        Assert.AreEqual("Pro Monthly", firstSubscription.GetProperty("planName").GetString());
        Assert.AreEqual(29900, firstSubscription.GetProperty("priceInCents").GetInt64());
        Assert.AreEqual("USD", firstSubscription.GetProperty("currency").GetString());
        Assert.AreEqual("active", firstSubscription.GetProperty("state").GetString());
        Assert.IsTrue(firstSubscription.GetProperty("nextBillingDate").GetDateTimeOffset() > DateTimeOffset.UtcNow);
        Assert.IsTrue(_maxio.RequestedNextBillingAt > DateTimeOffset.UtcNow.AddDays(27));

        var duplicate = await _client.PostAsJsonAsync("/api/subscriptions", new { ProductHandle = "eshop-pro" });
        Assert.AreEqual(HttpStatusCode.OK, duplicate.StatusCode);
        var duplicateBody = await duplicate.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(
            firstSubscription.GetProperty("subscriptionId").GetInt32(),
            duplicateBody.GetProperty("subscription").GetProperty("subscriptionId").GetInt32());

        var mineResponse = await _client.GetAsync("/api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.OK, mineResponse.StatusCode);
        var mine = await mineResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual("active", mine[0].GetProperty("state").GetString());
        Assert.AreEqual(29900, mine[0].GetProperty("priceInCents").GetInt64());
        Assert.AreEqual(1, _maxio.CustomerCreateCount);
        Assert.AreEqual(1, _maxio.SubscriptionCreateCount);
    }

    [TestMethod]
    public async Task CustomerCreateWithDroppedResponseIsReconciledByReference()
    {
        _maxio.DropCustomerResponseAfterPersist = true;

        var response = await _client.PostAsJsonAsync("/api/subscriptions", new { ProductHandle = "eshop-pro" });

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, _maxio.CustomerCreateCount);
        Assert.AreEqual(1, _maxio.SubscriptionCreateCount);

        var repeated = await _client.PostAsJsonAsync("/api/subscriptions", new { ProductHandle = "eshop-pro" });
        Assert.AreEqual(HttpStatusCode.OK, repeated.StatusCode);
        Assert.AreEqual(1, _maxio.CustomerCreateCount);
        Assert.AreEqual(1, _maxio.SubscriptionCreateCount);
    }

    [TestMethod]
    public async Task SubscriptionCreateWithDroppedResponseIsReconciledByReference()
    {
        _maxio.DropSubscriptionResponseAfterPersist = true;

        var response = await _client.PostAsJsonAsync("/api/subscriptions", new { ProductHandle = "eshop-pro" });

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, _maxio.CustomerCreateCount);
        Assert.AreEqual(1, _maxio.SubscriptionCreateCount);

        var repeated = await _client.PostAsJsonAsync("/api/subscriptions", new { ProductHandle = "eshop-pro" });
        Assert.AreEqual(HttpStatusCode.OK, repeated.StatusCode);
        Assert.AreEqual(1, _maxio.CustomerCreateCount);
        Assert.AreEqual(1, _maxio.SubscriptionCreateCount);
    }

    [TestMethod]
    public async Task ConcurrentSubscribeRequestsCreateOnlyOneCustomerAndSubscription()
    {
        var requests = Enumerable.Range(0, 6)
            .Select(_ => _client.PostAsJsonAsync("/api/subscriptions", new { ProductHandle = "eshop-pro" }))
            .ToArray();
        var responses = await Task.WhenAll(requests);

        try
        {
            Assert.AreEqual(1, _maxio.CustomerCreateCount);
            Assert.AreEqual(1, _maxio.SubscriptionCreateCount);
            Assert.IsTrue(responses.Any(response => response.StatusCode == HttpStatusCode.Created));
            Assert.IsTrue(responses.All(response => response.StatusCode is HttpStatusCode.Created
                or HttpStatusCode.OK
                or HttpStatusCode.Conflict));
        }
        finally
        {
            foreach (var response in responses)
            {
                response.Dispose();
            }
        }
    }

    [TestMethod]
    public async Task StalePendingClaimsCanBeRecoveredAfterAProcessFailure()
    {
        using (var scope = _factory.Services.CreateScope())
        {
            var identityDb = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = await userManager.FindByNameAsync("demouser@microsoft.com");
            Assert.IsNotNull(user);

            var stale = DateTimeOffset.UtcNow.AddMinutes(-10);
            identityDb.MaxioCustomerLinks.Add(new MaxioCustomerLink
            {
                UserId = user.Id,
                Reference = CustomerReference(user.Id),
                State = MaxioClaimStates.Pending,
                CreatedAt = stale,
                UpdatedAt = stale
            });
            identityDb.MaxioSubscriptionClaims.Add(new MaxioSubscriptionClaim
            {
                UserId = user.Id,
                ProductHandle = "eshop-pro",
                Reference = SubscriptionReference(user.Id, "eshop-pro"),
                State = MaxioClaimStates.Pending,
                CreatedAt = stale,
                UpdatedAt = stale
            });
            await identityDb.SaveChangesAsync();
        }

        var response = await _client.PostAsJsonAsync("/api/subscriptions", new { ProductHandle = "eshop-pro" });

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        Assert.AreEqual(1, _maxio.CustomerCreateCount);
        Assert.AreEqual(1, _maxio.SubscriptionCreateCount);
    }

    private static string CustomerReference(string userId) => "eshop-user:" + StableReference(userId);

    private static string SubscriptionReference(string userId, string productHandle) =>
        "eshop-subscription:" + StableReference(userId + "\0" + productHandle);

    private static string StableReference(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private sealed class FakeMaxioHandler : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, int> _customers = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, FakeSubscription> _subscriptions = new(StringComparer.Ordinal);
        private int _nextCustomerId = 100;
        private int _nextSubscriptionId = 900;
        private int _customerCreateCount;
        private int _subscriptionCreateCount;

        public bool DropCustomerResponseAfterPersist { get; set; }

        public bool DropSubscriptionResponseAfterPersist { get; set; }

        public int CustomerCreateCount => Volatile.Read(ref _customerCreateCount);

        public int SubscriptionCreateCount => Volatile.Read(ref _subscriptionCreateCount);

        public DateTimeOffset? RequestedNextBillingAt { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;

            if (request.Method == HttpMethod.Get && path.EndsWith("/products.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK,
                    "[{\"product\":{\"id\":7126957,\"name\":\"Pro Monthly\",\"handle\":\"eshop-pro\",\"price_in_cents\":29900,\"interval\":1,\"interval_unit\":\"month\",\"require_credit_card\":false}}]");
            }

            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                var reference = QueryValue(request.RequestUri, "reference");
                return _customers.TryGetValue(reference, out var customerId)
                    ? Json(HttpStatusCode.OK, CustomerJson(customerId, reference))
                    : Json(HttpStatusCode.NotFound, "{\"errors\":\"not found\"}");
            }

            if (request.Method == HttpMethod.Post && path == "/customers.json")
            {
                var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var reference = body.RootElement.GetProperty("customer").GetProperty("reference").GetString()!;
                var customerId = _customers.GetOrAdd(reference, _ => Interlocked.Increment(ref _nextCustomerId));
                Interlocked.Increment(ref _customerCreateCount);
                if (DropCustomerResponseAfterPersist)
                {
                    DropCustomerResponseAfterPersist = false;
                    throw new HttpRequestException("simulated lost customer response");
                }

                return Json(HttpStatusCode.Created, CustomerJson(customerId, reference));
            }

            if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
            {
                var reference = QueryValue(request.RequestUri, "reference");
                return _subscriptions.TryGetValue(reference, out var subscription)
                    ? Json(HttpStatusCode.OK, subscription.Json)
                    : Json(HttpStatusCode.NotFound, "{}");
            }

            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var resource = body.RootElement.GetProperty("subscription");
                var reference = resource.GetProperty("reference").GetString()!;
                var customerId = resource.GetProperty("customer_id").GetInt32();
                if (resource.TryGetProperty("next_billing_at", out var nextBillingAt))
                {
                    RequestedNextBillingAt = nextBillingAt.GetDateTimeOffset();
                }

                var json = SubscriptionJson(Interlocked.Increment(ref _nextSubscriptionId), reference);
                _subscriptions[reference] = new FakeSubscription(customerId, json);
                Interlocked.Increment(ref _subscriptionCreateCount);
                if (DropSubscriptionResponseAfterPersist)
                {
                    DropSubscriptionResponseAfterPersist = false;
                    throw new HttpRequestException("simulated lost subscription response");
                }

                return Json(HttpStatusCode.Created, json);
            }

            if (request.Method == HttpMethod.Get
                && path.StartsWith("/customers/", StringComparison.Ordinal)
                && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
            {
                var customerText = path.Split('/')[2];
                var customerId = int.Parse(customerText);
                var results = _subscriptions.Values
                    .Where(subscription => subscription.CustomerId == customerId)
                    .Select(subscription =>
                    {
                        using var document = JsonDocument.Parse(subscription.Json);
                        return "{\"subscription\":" + document.RootElement.GetProperty("subscription").GetRawText() + "}";
                    })
                    .ToArray();
                return Json(HttpStatusCode.OK, "[" + string.Join(",", results) + "]");
            }

            return Json(HttpStatusCode.NotFound, "{\"errors\":\"unexpected fake Maxio route\"}");
        }

        private static HttpResponseMessage Json(HttpStatusCode statusCode, string content)
        {
            return new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(content, Encoding.UTF8, "application/json")
            };
        }

        private static string CustomerJson(int customerId, string reference)
        {
            return "{\"customer\":{\"id\":" + customerId
                + ",\"reference\":" + JsonSerializer.Serialize(reference)
                + ",\"first_name\":\"Shopper\",\"last_name\":\"Customer\",\"email\":\"shopper@example.test\"}}";
        }

        private static string SubscriptionJson(int subscriptionId, string reference)
        {
            return "{\"subscription\":{\"id\":" + subscriptionId
                + ",\"state\":\"active\",\"product_price_in_cents\":29900,\"next_assessment_at\":\"2030-01-31T00:00:00Z\",\"currency\":\"USD\",\"reference\":"
                + JsonSerializer.Serialize(reference)
                + ",\"product\":{\"name\":\"Pro Monthly\",\"handle\":\"eshop-pro\",\"price_in_cents\":29900,\"interval\":1,\"interval_unit\":\"month\"}}}";
        }

        private static string QueryValue(Uri uri, string key)
        {
            foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var pieces = part.Split('=', 2);
                if (Uri.UnescapeDataString(pieces[0]) == key)
                {
                    return pieces.Length == 1 ? string.Empty : Uri.UnescapeDataString(pieces[1].Replace('+', ' '));
                }
            }

            return string.Empty;
        }

        private sealed record FakeSubscription(int CustomerId, string Json);
    }
}
