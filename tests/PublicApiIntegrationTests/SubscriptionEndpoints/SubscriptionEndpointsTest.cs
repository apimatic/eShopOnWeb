using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Integration tests for the Maxio-backed subscription endpoints.
/// The Maxio client is replaced with an in-memory stub so the tests never
/// touch a real Maxio site and can assert the idempotency guarantees.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private static WebApplicationFactory<Program> _application = null!;
    private static StubMaxioClient _stub = null!;

    [ClassInitialize]
    public static void ClassInitialize(TestContext _)
    {
        _stub = new StubMaxioClient();
        _application = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                // Pin the test host to plain HTTP. When the surrounding environment
                // exports ASPNETCORE_URLS with an HTTPS endpoint, the app's HTTPS
                // redirection middleware 307-redirects the test client, and the
                // Authorization header is dropped on the cross-origin redirect —
                // which would turn every authorized request into a 401.
                builder.UseSetting(WebHostDefaults.ServerUrlsKey, "http://localhost:0");

                builder.ConfigureServices(services =>
                {
                    // Replace the typed Maxio HTTP client with the in-memory stub.
                    var descriptor = services.FirstOrDefault(d => d.ServiceType == typeof(IMaxioClient));
                    if (descriptor is not null)
                    {
                        services.Remove(descriptor);
                    }

                    services.AddSingleton<IMaxioClient>(_stub);
                });
            });
    }

    [ClassCleanup]
    public static void ClassCleanup()
    {
        _application.Dispose();
    }

    [TestInitialize]
    public void TestInitialize()
    {
        // Each test asserts on the stub's call history, so start from a clean slate.
        _stub.Reset();
    }

    private static HttpClient NewClient() => _application.CreateClient();

    private static void Authenticate(HttpClient client)
    {
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
    }

    private static async Task<JsonElement> GetJsonAsync(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(body).RootElement;
    }

    [TestMethod]
    public async Task PlanList_WithoutToken_ReturnsUnauthorized()
    {
        var response = await NewClient().GetAsync("api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task PlanList_WithToken_ReturnsConfiguredPlans()
    {
        var client = NewClient();
        Authenticate(client);

        var root = await GetJsonAsync(await client.GetAsync("api/subscription-plans"));

        Assert.IsTrue(root.TryGetProperty("subscriptionPlans", out var plans));
        Assert.AreEqual(2, plans.GetArrayLength());

        // Sorted by price ascending by the service.
        var first = plans[0];
        Assert.AreEqual("basic-plan", first.GetProperty("handle").GetString());
        Assert.AreEqual(2900, first.GetProperty("priceInCents").GetInt32());

        var second = plans[1];
        Assert.AreEqual("eshop-pro", second.GetProperty("handle").GetString());
        Assert.AreEqual(29900, second.GetProperty("priceInCents").GetInt32());
    }

    [TestMethod]
    public async Task Subscribe_WithToken_CreatesCustomerAndSubscription()
    {
        var client = NewClient();
        Authenticate(client);

        var content = new StringContent(
            JsonSerializer.Serialize(new { planHandle = "eshop-pro" }),
            Encoding.UTF8, "application/json");

        var root = await GetJsonAsync(await client.PostAsync("api/subscriptions", content));

        Assert.IsTrue(root.TryGetProperty("subscription", out var subscription));
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual("eshop-pro", subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual(29900, subscription.GetProperty("priceInCents").GetInt32());
        Assert.IsNotNull(subscription.GetProperty("nextBillingDate").GetString());

        // A Maxio customer was created for the caller.
        Assert.AreEqual(1, _stub.CreatedCustomers.Count);
        Assert.AreEqual(1, _stub.CreatedSubscriptions.Count);
    }

    [TestMethod]
    public async Task Subscribe_Twice_IsIdempotent()
    {
        var client = NewClient();
        Authenticate(client);

        var content = new StringContent(
            JsonSerializer.Serialize(new { planHandle = "eshop-pro" }),
            Encoding.UTF8, "application/json");

        var first = await GetJsonAsync(await client.PostAsync("api/subscriptions", content));
        var second = await GetJsonAsync(await client.PostAsync("api/subscriptions", content));

        var firstId = first.GetProperty("subscription").GetProperty("id").GetInt64();
        var secondId = second.GetProperty("subscription").GetProperty("id").GetInt64();

        Assert.AreEqual(firstId, secondId);

        // The stub only saw one customer and one subscription creation despite two calls.
        Assert.AreEqual(1, _stub.CreatedCustomers.Count);
        Assert.AreEqual(1, _stub.CreatedSubscriptions.Count);
    }

    [TestMethod]
    public async Task Subscribe_UnknownPlan_ReturnsNotFound()
    {
        var client = NewClient();
        Authenticate(client);

        var content = new StringContent(
            JsonSerializer.Serialize(new { planHandle = "does-not-exist" }),
            Encoding.UTF8, "application/json");

        var response = await client.PostAsync("api/subscriptions", content);
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task Subscribe_WithoutPlanHandle_ReturnsBadRequest()
    {
        var client = NewClient();
        Authenticate(client);

        var content = new StringContent("{}", Encoding.UTF8, "application/json");
        var response = await client.PostAsync("api/subscriptions", content);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task MySubscriptions_WithoutToken_ReturnsUnauthorized()
    {
        var response = await NewClient().GetAsync("api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task MySubscriptions_AfterSubscribe_ReturnsSubscription()
    {
        var client = NewClient();
        Authenticate(client);

        var content = new StringContent(
            JsonSerializer.Serialize(new { planHandle = "basic-plan" }),
            Encoding.UTF8, "application/json");
        await GetJsonAsync(await client.PostAsync("api/subscriptions", content));

        var root = await GetJsonAsync(await client.GetAsync("api/my-subscriptions"));

        Assert.IsTrue(root.TryGetProperty("subscriptions", out var subscriptions));
        Assert.AreEqual(1, subscriptions.GetArrayLength());
        Assert.AreEqual("basic-plan", subscriptions[0].GetProperty("planHandle").GetString());
        Assert.AreEqual("active", subscriptions[0].GetProperty("state").GetString());
    }

    /// <summary>
    /// In-memory stand-in for the Maxio API used by the tests above.
    /// </summary>
    private class StubMaxioClient : IMaxioClient
    {
        private readonly Dictionary<string, MaxioCustomer> _customers = new();
        private readonly Dictionary<long, List<MaxioSubscription>> _subscriptions = new();
        private long _nextSubscriptionId = 1000;

        public List<MaxioCustomer> CreatedCustomers { get; } = new();
        public List<MaxioSubscription> CreatedSubscriptions { get; } = new();

        public void Reset()
        {
            _customers.Clear();
            _subscriptions.Clear();
            _nextSubscriptionId = 1000;
            CreatedCustomers.Clear();
            CreatedSubscriptions.Clear();
        }

        public Task<IReadOnlyList<MaxioPlan>> GetProductFamilyPlansAsync(CancellationToken cancellationToken = default)
        {
            IReadOnlyList<MaxioPlan> plans = new List<MaxioPlan>
            {
                new() { Id = 1, Handle = "eshop-pro", Name = "Pro Plan", PriceInCents = 29900, Interval = 1, IntervalUnit = "month" },
                new() { Id = 2, Handle = "basic-plan", Name = "Basic Plan", PriceInCents = 2900, Interval = 1, IntervalUnit = "month" }
            };
            return Task.FromResult(plans);
        }

        public Task<MaxioCustomer?> GetCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
        {
            _customers.TryGetValue(reference, out var customer);
            return Task.FromResult(customer);
        }

        public Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerCreate customer, CancellationToken cancellationToken = default)
        {
            var created = new MaxioCustomer
            {
                Id = _customers.Count + 1,
                Reference = customer.Customer.Reference,
                Email = customer.Customer.Email,
                FirstName = customer.Customer.FirstName,
                LastName = customer.Customer.LastName
            };
            _customers[created.Reference!] = created;
            CreatedCustomers.Add(created);
            return Task.FromResult(created);
        }

        public Task<MaxioSubscription> CreateSubscriptionAsync(string productHandle, long customerId, CancellationToken cancellationToken = default)
        {
            var subscription = new MaxioSubscription
            {
                Id = Interlocked.Increment(ref _nextSubscriptionId),
                State = "active",
                ProductPriceInCents = productHandle == "eshop-pro" ? 29900 : 2900,
                CurrentPeriodEndsAt = DateTimeOffset.UtcNow.AddDays(30),
                CreatedAt = DateTimeOffset.UtcNow,
                Product = new MaxioPlan
                {
                    Handle = productHandle,
                    Name = productHandle == "eshop-pro" ? "Pro Plan" : "Basic Plan",
                    PriceInCents = productHandle == "eshop-pro" ? 29900 : 2900
                }
            };

            if (!_subscriptions.TryGetValue(customerId, out var list))
            {
                list = new List<MaxioSubscription>();
                _subscriptions[customerId] = list;
            }

            list.Add(subscription);
            CreatedSubscriptions.Add(subscription);
            return Task.FromResult(subscription);
        }

        public Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<MaxioSubscription> subscriptions =
                _subscriptions.TryGetValue(customerId, out var list) ? list.ToList() : new List<MaxioSubscription>();
            return Task.FromResult(subscriptions);
        }
    }
}