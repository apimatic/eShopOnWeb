using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxio _maxio = new();
    private readonly List<IDisposable> _disposables = new();

    [TestInitialize]
    public void SeedCatalog()
    {
        _maxio.AddProduct("gold", 29900);
        _maxio.AddProduct("silver", 2900);
        _maxio.AddProduct("card-only", 500, requireCreditCard: true);
    }

    [TestCleanup]
    public void Cleanup() => _disposables.ForEach(d => d.Dispose());

    // Overrides every Maxio setting, so a developer's own user-secrets never reach these tests.
    private HttpClient CreateClient(string? token, Action<MaxioOptions>? configure = null)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<MaxioOptions>(options =>
            {
                options.ApiKey = "test-key";
                options.Subdomain = "test-site";
                options.ProductFamilyHandle = FakeMaxio.FamilyHandle;
                options.BaseUrl = null;
                configure?.Invoke(options);
            });
            services.AddHttpClient(MaxioServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => _maxio);
        }));
        _disposables.Add(factory);

        // Straight to https: following the redirect from http would drop the Authorization header.
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return client;
    }

    private HttpClient CreateUserClient(Action<MaxioOptions>? configure = null) =>
        CreateClient(ApiTokenHelper.GetNormalUserToken(), configure);

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string? planHandle) =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle });

    private static async Task<T> Read<T>(HttpResponseMessage response) =>
        (await response.Content.ReadAsStringAsync()).FromJson<T>()!;

    private static async Task<List<SubscriptionDto>> MySubscriptions(HttpClient client) =>
        (await Read<ListMySubscriptionsResponse>(await client.GetAsync("api/my-subscriptions"))).Subscriptions;

    [TestMethod]
    public async Task RejectsAnonymousCallers()
    {
        var client = CreateClient(token: null);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe(client, "gold")).StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsPlansOfConfiguredFamily()
    {
        var response = await CreateUserClient().GetAsync("api/subscription-plans");
        var plans = (await Read<ListSubscriptionPlansResponse>(response)).SubscriptionPlans;

        CollectionAssert.AreEqual(new[] { "card-only", "silver", "gold" }, plans.Select(p => p.Handle).ToArray());
        var gold = plans.Last();
        Assert.AreEqual(299.00m, gold.Price);
        Assert.AreEqual("USD", gold.Currency);
        Assert.AreEqual(1, gold.Interval);
        Assert.AreEqual("month", gold.IntervalUnit);
        Assert.IsFalse(gold.RequiresPaymentMethod);
        Assert.IsTrue(plans.First().RequiresPaymentMethod);
    }

    [TestMethod]
    public async Task ListsPlansBeyondFirstPage()
    {
        for (var i = 0; i < 250; i++)
        {
            _maxio.AddProduct($"extra-{i}", 100);
        }

        var response = await CreateUserClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(253, (await Read<ListSubscriptionPlansResponse>(response)).SubscriptionPlans.Count);
    }

    [TestMethod]
    public async Task SubscribesAndShowsSubscriptionInAccount()
    {
        var client = CreateUserClient();
        Assert.AreEqual(0, (await MySubscriptions(client)).Count);
        Assert.AreEqual(0, _maxio.Customers.Count, "Reading must not create a customer.");

        var response = await Subscribe(client, "gold");
        var result = await Read<CreateSubscriptionResponse>(response);

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.IsFalse(result.AlreadySubscribed);
        Assert.AreEqual("gold", result.Subscription.PlanHandle);
        Assert.AreEqual(299.00m, result.Subscription.Price);
        Assert.AreEqual("active", result.Subscription.State);
        Assert.AreEqual(new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero), result.Subscription.NextBillingDate);
        Assert.AreEqual("demouser@microsoft.com", (string?)_maxio.Customers.Single()["email"]);
        Assert.AreEqual("remittance", (string?)_maxio.Subscriptions.Single()["payment_collection_method"]);

        Assert.AreEqual(result.Subscription.Id, (await MySubscriptions(client)).Single().Id);
    }

    [TestMethod]
    public async Task ConcurrentSubscribesCreateOneCustomerAndOneSubscription()
    {
        _maxio.CreationTime = TimeSpan.FromMilliseconds(700);
        // Two hosts, because app instances share nothing but Maxio.
        var clients = new[] { CreateUserClient(), CreateUserClient() };

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Subscribe(clients[i % 2], "gold")));
        var results = await Task.WhenAll(responses.Select(Read<CreateSubscriptionResponse>));

        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(7, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.IsTrue(results.All(r => r.Subscription.State == "active" && r.Subscription.NextBillingDate is not null));
    }

    [TestMethod]
    public async Task RecoversWhenCreateSucceedsButResponseIsLost()
    {
        _maxio.LoseNextSubscriptionResponse = true;

        var response = await Subscribe(CreateUserClient(), "gold");

        Assert.IsTrue(response.IsSuccessStatusCode);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    [DataRow("canceled")]
    [DataRow("expired")]
    public async Task CanSubscribeAgainAfterSubscriptionEnded(string endedState)
    {
        var client = CreateUserClient();
        await Subscribe(client, "gold");
        _maxio.Subscriptions.Single()["state"] = endedState;

        var response = await Subscribe(client, "gold");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var mine = await MySubscriptions(client);
        Assert.AreEqual(2, mine.Count);
        Assert.IsNull(mine.Single(s => s.State == endedState).NextBillingDate);
    }

    [TestMethod]
    [DataRow("past_due")]
    [DataRow("on_hold")]
    [DataRow("a_state_maxio_adds_later")]
    public async Task DoesNotSubscribeTwiceWhileSubscriptionHasNotEnded(string state)
    {
        var client = CreateUserClient();
        await Subscribe(client, "gold");
        _maxio.Subscriptions.Single()["state"] = state;

        var response = await Subscribe(client, "GOLD");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsTrue((await Read<CreateSubscriptionResponse>(response)).AlreadySubscribed);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task KeepsUsersApart()
    {
        var user = CreateUserClient();
        var admin = CreateClient(ApiTokenHelper.GetAdminUserToken());

        await Subscribe(user, "gold");
        await Subscribe(admin, "silver");

        Assert.AreEqual(2, _maxio.Customers.Count);
        Assert.AreEqual("gold", (await MySubscriptions(user)).Single().PlanHandle);
        Assert.AreEqual("silver", (await MySubscriptions(admin)).Single().PlanHandle);
    }

    [TestMethod]
    [DataRow("not-a-plan", HttpStatusCode.NotFound)]
    [DataRow("card-only", HttpStatusCode.UnprocessableEntity)]
    [DataRow(" ", HttpStatusCode.BadRequest)]
    [DataRow(null, HttpStatusCode.BadRequest)]
    public async Task RefusesPlanWithoutTouchingBilling(string? planHandle, HttpStatusCode expected)
    {
        var response = await Subscribe(CreateUserClient(), planHandle);

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _maxio.Customers.Count);
    }

    [TestMethod]
    public async Task ReturnsBadRequestForMalformedBody()
    {
        var response = await CreateUserClient().PostAsync("api/subscriptions", new StringContent("{oops", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task HidesProviderDetailWhenSubscriptionIsRejected()
    {
        _maxio.Intercept = r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/subscriptions.json"
            ? FakeMaxio.Rejection("Your trial has ended, please contact sales.")
            : null;

        var response = await Subscribe(CreateUserClient(), "gold");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("contact sales"));
        Assert.AreEqual(1, _maxio.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Unauthorized, HttpStatusCode.ServiceUnavailable, 1)]
    [DataRow(HttpStatusCode.TooManyRequests, HttpStatusCode.ServiceUnavailable, 1)]
    [DataRow(HttpStatusCode.BadGateway, HttpStatusCode.ServiceUnavailable, 3)]
    [DataRow(HttpStatusCode.BadRequest, HttpStatusCode.BadGateway, 1)]
    public async Task MapsProviderFailures(HttpStatusCode fromMaxio, HttpStatusCode expected, int expectedCalls)
    {
        _maxio.Intercept = _ =>
        {
            var failure = new HttpResponseMessage(fromMaxio) { Content = new StringContent("provider detail") };
            failure.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(120));
            return failure;
        };

        var response = await CreateUserClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(expectedCalls, _maxio.Requests.Count);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("provider detail"));
        if (fromMaxio == HttpStatusCode.TooManyRequests)
        {
            Assert.AreEqual(TimeSpan.FromSeconds(120), response.Headers.RetryAfter?.Delta);
        }
    }

    [TestMethod]
    public async Task WorksWithoutSiteSettings()
    {
        _maxio.Intercept = r => r.RequestUri!.AbsolutePath == "/site.json" ? new HttpResponseMessage(HttpStatusCode.Forbidden) : null;
        var client = CreateUserClient();

        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe(client, "gold")).StatusCode);
    }

    [TestMethod]
    public async Task UsesInvoiceCollectionOnLegacySites()
    {
        _maxio.RelationshipInvoicing = false;

        await Subscribe(CreateUserClient(), "gold");

        Assert.AreEqual("invoice", (string?)_maxio.Subscriptions.Single()["payment_collection_method"]);
    }

    [TestMethod]
    [DataRow(null, "https://test-site.chargify.com/")]
    [DataRow("", "https://test-site.chargify.com/")]
    [DataRow("https://billing.example.test:8443/maxio", "https://billing.example.test:8443/maxio/")]
    [DataRow("https://billing.example.test:8443/maxio/", "https://billing.example.test:8443/maxio/")]
    public async Task SendsRequestsToConfiguredAddress(string? baseUrl, string expectedPrefix)
    {
        await CreateUserClient(o => o.BaseUrl = baseUrl).GetAsync("api/subscription-plans");

        var request = _maxio.Requests.First();
        Assert.IsTrue(request.RequestUri!.AbsoluteUri.StartsWith(expectedPrefix + "product_families/"), request.RequestUri.AbsoluteUri);
        Assert.AreEqual(Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x")), request.Headers.Authorization?.Parameter);
    }

    [TestMethod]
    public async Task ReportsUnavailableWhenNotConfigured()
    {
        var client = CreateUserClient(o => o.ApiKey = null);

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync("api/catalog-brands")).StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }
}
