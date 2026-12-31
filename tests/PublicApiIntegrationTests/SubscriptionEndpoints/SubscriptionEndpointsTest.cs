using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeBilling _billing = new();
    private WebApplicationFactory<Program> _application = default!;

    [TestInitialize]
    public void Initialize()
    {
        // The real gateway is replaced, so these tests never call Maxio.
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IBillingGateway>(_billing)));
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    private HttpClient Client(string? token = null)
    {
        // Https, so the redirect middleware does not bounce the request and drop the token.
        var client = _application.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    [TestMethod]
    public async Task RequireABearerToken()
    {
        var client = Client();

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" })).StatusCode);
    }

    [TestMethod]
    public async Task SubscribeOnceAndShowItInTheAccount()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());

        var plans = await ReadJson(await client.GetAsync("api/subscription-plans"));
        var plan = plans.GetProperty("subscriptionPlans")[0];
        Assert.AreEqual(299m, plan.GetProperty("price").GetDecimal());

        var created = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });
        var repeated = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });

        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, repeated.StatusCode);
        Assert.IsTrue((await ReadJson(repeated)).GetProperty("alreadySubscribed").GetBoolean());
        Assert.AreEqual("eshop:demouser@microsoft.com", _billing.CustomerReference);

        var mine = (await ReadJson(await client.GetAsync("api/my-subscriptions"))).GetProperty("subscriptions");
        Assert.AreEqual(1, mine.GetArrayLength());
        Assert.AreEqual("active", mine[0].GetProperty("state").GetString());
        Assert.AreEqual(JsonValueKind.String, mine[0].GetProperty("nextBillingDate").ValueKind);
    }

    [TestMethod]
    public async Task RejectBadRequests()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());

        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("api/subscriptions", new { })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsync("api/subscriptions", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound,
            (await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "nope" })).StatusCode);
    }

    private static async Task<JsonElement> ReadJson(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private class FakeBilling : IBillingGateway
    {
        private readonly List<CustomerSubscription> _subscriptions = new();

        public string? CustomerReference { get; private set; }

        public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SubscriptionPlan>>(new[]
            {
                new SubscriptionPlan("pro", "Pro", null, 29900, "USD", 1, "month", null, null, null, null, false)
            });

        public Task<long?> FindCustomerIdAsync(string reference, CancellationToken cancellationToken = default) =>
            Task.FromResult<long?>(reference == CustomerReference ? 1 : null);

        public Task<long> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
        {
            CustomerReference = customer.Reference;
            return Task.FromResult(1L);
        }

        public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CustomerSubscription>>(_subscriptions.ToList());

        public Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
            CancellationToken cancellationToken = default)
        {
            var subscription = new CustomerSubscription(1, reference, planHandle, "Pro", 29900, "USD", 1, "month", "active",
                DateTimeOffset.UtcNow.AddMonths(1), DateTimeOffset.UtcNow, false);
            _subscriptions.Add(subscription);
            return Task.FromResult(subscription);
        }
    }
}
