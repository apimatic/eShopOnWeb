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
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxioHandler _maxio = new();
    private WebApplicationFactory<Program> _application = null!;

    [TestInitialize]
    public void Initialize()
    {
        _application = CreateApplication("http://maxio.test");
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    // The configuration is always overridden, as the developer's user-secrets would otherwise point at a real site.
    private WebApplicationFactory<Program> CreateApplication(string baseUrl, string apiKey = "test-key") =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:ApiKey"] = apiKey,
                ["Maxio:Subdomain"] = "",
                ["Maxio:ProductFamilyHandle"] = "test-family",
                ["Maxio:BaseUrl"] = baseUrl
            }));
            builder.ConfigureServices(services =>
                services.ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => _maxio)));
        });

    private HttpClient CreateClient(string? token)
    {
        // https, because a redirect from http would drop the token
        var client = _application.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string? planHandle) =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle });

    [TestMethod]
    public async Task RequireAuthentication()
    {
        var client = CreateClient(null);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe(client, "test-pro")).StatusCode);
    }

    [TestMethod]
    public async Task ListsPlans()
    {
        var response = await CreateClient(ApiTokenHelper.GetNormalUserToken()).GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        CollectionAssert.AreEqual(new[] { "test-card", "test-pro" }, response!.SubscriptionPlans.Select(p => p.Handle).ToArray());
        Assert.AreEqual(299m, response.SubscriptionPlans[1].Price);
        Assert.AreEqual("USD", response.SubscriptionPlans[1].Currency);
    }

    [TestMethod]
    public async Task SubscribesAndShowsSubscriptionToItsOwnerOnly()
    {
        var client = CreateClient(ApiTokenHelper.GetNormalUserToken());

        var first = await Subscribe(client, "test-pro");
        var second = await Subscribe(client, "test-pro");

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var created = (await first.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!;
        var repeated = (await second.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!;
        Assert.IsFalse(created.AlreadySubscribed);
        Assert.IsTrue(repeated.AlreadySubscribed);
        Assert.AreEqual(created.Subscription!.Id, repeated.Subscription!.Id);
        Assert.AreEqual("test-pro", created.Subscription.PlanHandle);
        Assert.AreEqual(299m, created.Subscription.Price);
        Assert.AreEqual("active", created.Subscription.State);
        Assert.AreEqual(new DateTimeOffset(2027, 1, 31, 11, 44, 21, TimeSpan.Zero), created.Subscription.NextBillingDate);

        var mine = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(created.Subscription.Id, mine!.Subscriptions.Single().Id);
        var others = await CreateClient(ApiTokenHelper.GetAdminUserToken()).GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(0, others!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        var client = CreateClient(ApiTokenHelper.GetNormalUserToken());

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Subscribe(client, "test-pro")));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(9, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task RejectsInvalidRequests()
    {
        var client = CreateClient(ApiTokenHelper.GetNormalUserToken());

        Assert.AreEqual(HttpStatusCode.BadRequest, (await Subscribe(client, null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsync("api/subscriptions", new StringContent("{", Encoding.UTF8, "application/json"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Subscribe(client, "unknown")).StatusCode);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await Subscribe(client, "test-card")).StatusCode);
        Assert.AreEqual(0, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task AnswersServiceUnavailableWhenMaxioIsDown()
    {
        _maxio.IsDown = true;

        var response = await CreateClient(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "temporarily unavailable");
    }

    [TestMethod]
    public async Task MissingConfigurationOnlyAffectsSubscriptions()
    {
        _application.Dispose();
        _application = CreateApplication("", apiKey: "");
        var client = CreateClient(ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("Maxio"));
        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync("api/catalog-brands")).StatusCode);
    }
}
