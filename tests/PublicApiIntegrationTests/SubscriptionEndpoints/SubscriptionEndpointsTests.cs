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
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Endpoint-level tests for the Maxio subscription billing flow. The Maxio
/// client is replaced with an in-memory fake, so no real API calls are made;
/// the tests exercise routing, JWT authentication, caller identity resolution,
/// request/response contracts and the idempotent subscribe behavior.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTests
{
    private const string ProPlanHandle = "eshop-pro";
    private const string BasicPlanHandle = "basic-plan";
    private const string TestFamilyHandle = "test-family";

    private static readonly MaxioProduct[] SeededProducts =
    {
        new()
        {
            Id = 7130999,
            Name = "Pro Plan",
            Handle = ProPlanHandle,
            PriceInCents = 29900,
            Interval = 1,
            IntervalUnit = "month",
            ProductFamily = new MaxioProductFamily { Id = 3026731, Name = "Test Family", Handle = TestFamilyHandle },
        },
        new()
        {
            Id = 7131000,
            Name = "Basic Plan",
            Handle = BasicPlanHandle,
            PriceInCents = 2900,
            Interval = 1,
            IntervalUnit = "month",
            ProductFamily = new MaxioProductFamily { Id = 3026731, Name = "Test Family", Handle = TestFamilyHandle },
        },
        new()
        {
            Id = 9999999,
            Name = "Other Family Plan",
            Handle = "other-family-plan",
            PriceInCents = 100,
            Interval = 1,
            IntervalUnit = "month",
            ProductFamily = new MaxioProductFamily { Id = 1, Name = "Other", Handle = "other-family" },
        },
    };

    /// <summary>Stateful in-memory fake of the Maxio client.</summary>
    private sealed class FakeMaxioClient : IMaxioClient
    {
        private readonly Dictionary<string, MaxioCustomer> _customers = new();
        private readonly Dictionary<long, List<MaxioSubscription>> _subscriptions = new();
        private long _nextCustomerId = 100;
        private long _nextSubscriptionId = 500;

        public int CreateCustomerCalls { get; private set; }
        public int CreateSubscriptionCalls { get; private set; }
        public List<MaxioCustomer> CreatedCustomers { get; } = new();

        public Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(int page, int perPage, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<MaxioProduct> products = page == 1 ? SeededProducts : Array.Empty<MaxioProduct>();
            return Task.FromResult(products);
        }

        public Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
        {
            _customers.TryGetValue(reference, out var customer);
            return Task.FromResult(customer);
        }

        public Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomerRequest request, CancellationToken cancellationToken = default)
        {
            CreateCustomerCalls++;

            var customer = new MaxioCustomer
            {
                Id = _nextCustomerId++,
                FirstName = request.Customer.FirstName,
                LastName = request.Customer.LastName,
                Email = request.Customer.Email,
                Reference = request.Customer.Reference,
                CreatedAt = DateTimeOffset.UtcNow,
            };

            _customers[customer.Reference!] = customer;
            CreatedCustomers.Add(customer);
            return Task.FromResult(customer);
        }

        public Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<MaxioSubscription> subscriptions =
                _subscriptions.TryGetValue(customerId, out var list) ? list : (IReadOnlyList<MaxioSubscription>)Array.Empty<MaxioSubscription>();
            return Task.FromResult(subscriptions);
        }

        public Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscriptionRequest request, CancellationToken cancellationToken = default)
        {
            CreateSubscriptionCalls++;

            var customer = _customers.Values.Single(c => c.Id == request.Subscription.CustomerId);
            var product = SeededProducts.Single(p => p.Handle == request.Subscription.ProductHandle);

            var subscription = new MaxioSubscription
            {
                Id = _nextSubscriptionId++,
                State = "active",
                Customer = customer,
                Product = product,
                CurrentPeriodStartedAt = DateTimeOffset.UtcNow,
                CurrentPeriodEndsAt = DateTimeOffset.UtcNow.AddMonths(1),
                NextAssessmentAt = DateTimeOffset.UtcNow.AddMonths(1),
                ActivatedAt = DateTimeOffset.UtcNow,
                CreatedAt = DateTimeOffset.UtcNow,
            };

            if (!_subscriptions.TryGetValue(customer.Id, out var list))
            {
                list = new List<MaxioSubscription>();
                _subscriptions[customer.Id] = list;
            }

            list.Add(subscription);
            return Task.FromResult(subscription);
        }
    }

    private static WebApplicationFactory<Program> CreateFactory(FakeMaxioClient fakeClient) =>
        new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<IMaxioClient>(fakeClient);

                // Pin the Maxio configuration so the tests never depend on
                // ambient user-secrets/environment values and never call the
                // real Maxio API.
                services.PostConfigure<MaxioOptions>(options =>
                {
                    options.ApiKey = "test-api-key";
                    options.Subdomain = "test-site";
                    options.ProductFamilyHandle = TestFamilyHandle;
                    options.BaseUrl = null;
                });
            }));

    private static HttpRequestMessage Authorized(HttpMethod method, string uri, object? body = null)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        if (body is not null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        }

        return request;
    }

    [TestMethod]
    public async Task SubscriptionPlans_RequireAuthentication()
    {
        using var factory = CreateFactory(new FakeMaxioClient());
        var client = factory.CreateClient();

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionPlans_ReturnPlansOfConfiguredFamilyOnly()
    {
        using var factory = CreateFactory(new FakeMaxioClient());
        var client = factory.CreateClient();

        var response = await client.SendAsync(Authorized(HttpMethod.Get, "api/subscription-plans"));
        response.EnsureSuccessStatusCode();

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var plans = document.RootElement.GetProperty("subscriptionPlans").EnumerateArray().ToList();

        Assert.AreEqual(2, plans.Count);
        Assert.IsTrue(plans.Any(p => p.GetProperty("handle").GetString() == ProPlanHandle));
        Assert.IsTrue(plans.Any(p => p.GetProperty("handle").GetString() == BasicPlanHandle));
        Assert.IsFalse(plans.Any(p => p.GetProperty("handle").GetString() == "other-family-plan"));

        var pro = plans.Single(p => p.GetProperty("handle").GetString() == ProPlanHandle);
        Assert.AreEqual(29900, pro.GetProperty("priceInCents").GetInt32());
        Assert.AreEqual("month", pro.GetProperty("intervalUnit").GetString());
    }

    [TestMethod]
    public async Task Subscribe_ProvisionsCustomerAndEnrollsInPlan()
    {
        var fakeClient = new FakeMaxioClient();
        using var factory = CreateFactory(fakeClient);
        var client = factory.CreateClient();

        var response = await client.SendAsync(Authorized(HttpMethod.Post, "api/subscriptions", new { planHandle = ProPlanHandle }));
        response.EnsureSuccessStatusCode();

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var subscription = document.RootElement.GetProperty("subscription");

        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(ProPlanHandle, subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual(29900, subscription.GetProperty("priceInCents").GetInt32());
        Assert.IsFalse(subscription.GetProperty("nextAssessmentAt").ValueKind == JsonValueKind.Null);

        Assert.AreEqual(1, fakeClient.CreateCustomerCalls);
        Assert.AreEqual(1, fakeClient.CreateSubscriptionCalls);

        Assert.AreEqual(1, fakeClient.CreatedCustomers.Count);
        var customer = fakeClient.CreatedCustomers[0];
        Assert.IsTrue(customer.Reference!.StartsWith("eshop-", StringComparison.Ordinal));
        Assert.IsFalse(string.IsNullOrWhiteSpace(customer.Email));
        Assert.IsFalse(string.IsNullOrWhiteSpace(customer.FirstName));
        Assert.IsFalse(string.IsNullOrWhiteSpace(customer.LastName));
    }

    [TestMethod]
    public async Task Subscribe_TwiceIsIdempotent()
    {
        var fakeClient = new FakeMaxioClient();
        using var factory = CreateFactory(fakeClient);
        var client = factory.CreateClient();

        var first = await client.SendAsync(Authorized(HttpMethod.Post, "api/subscriptions", new { planHandle = ProPlanHandle }));
        first.EnsureSuccessStatusCode();

        var second = await client.SendAsync(Authorized(HttpMethod.Post, "api/subscriptions", new { planHandle = ProPlanHandle }));
        second.EnsureSuccessStatusCode();

        using var firstDocument = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        using var secondDocument = JsonDocument.Parse(await second.Content.ReadAsStringAsync());

        Assert.AreEqual(
            firstDocument.RootElement.GetProperty("subscription").GetProperty("id").GetInt64(),
            secondDocument.RootElement.GetProperty("subscription").GetProperty("id").GetInt64());

        // The second call must not have created another customer or subscription.
        Assert.AreEqual(1, fakeClient.CreateCustomerCalls);
        Assert.AreEqual(1, fakeClient.CreateSubscriptionCalls);
    }

    [TestMethod]
    public async Task Subscribe_WithoutPlanHandleIsBadRequest()
    {
        using var factory = CreateFactory(new FakeMaxioClient());
        var client = factory.CreateClient();

        var response = await client.SendAsync(Authorized(HttpMethod.Post, "api/subscriptions", new { planHandle = "" }));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task Subscribe_WithoutAuthenticationIsRejected()
    {
        using var factory = CreateFactory(new FakeMaxioClient());
        var client = factory.CreateClient();

        var response = await client.PostAsync("api/subscriptions",
            new StringContent(JsonSerializer.Serialize(new { planHandle = ProPlanHandle }), Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task MySubscriptions_ReflectsEnrollment()
    {
        var fakeClient = new FakeMaxioClient();
        using var factory = CreateFactory(fakeClient);
        var client = factory.CreateClient();

        var before = await client.SendAsync(Authorized(HttpMethod.Get, "api/my-subscriptions"));
        before.EnsureSuccessStatusCode();
        using var beforeDocument = JsonDocument.Parse(await before.Content.ReadAsStringAsync());
        Assert.AreEqual(0, beforeDocument.RootElement.GetProperty("subscriptions").GetArrayLength());

        var subscribe = await client.SendAsync(Authorized(HttpMethod.Post, "api/subscriptions", new { planHandle = BasicPlanHandle }));
        subscribe.EnsureSuccessStatusCode();

        var after = await client.SendAsync(Authorized(HttpMethod.Get, "api/my-subscriptions"));
        after.EnsureSuccessStatusCode();
        using var afterDocument = JsonDocument.Parse(await after.Content.ReadAsStringAsync());
        var subscriptions = afterDocument.RootElement.GetProperty("subscriptions").EnumerateArray().ToList();

        Assert.AreEqual(1, subscriptions.Count);
        Assert.AreEqual(BasicPlanHandle, subscriptions[0].GetProperty("planHandle").GetString());
        Assert.AreEqual("active", subscriptions[0].GetProperty("state").GetString());
    }

}
