using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    [TestMethod]
    public async Task GetPlans_ReturnsPlansInConfiguredFamily()
    {
        using var factory = CreateFactory(new FakeMaxioClient());
        var client = CreateClient(factory);
        SetToken(client);

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>();
        CollectionAssert.AreEquivalent(new[] { "pro-plan", "basic-plan" }, model!.Plans.Select(p => p.Handle).ToList());
    }

    [TestMethod]
    public async Task Subscribe_IsIdempotentAndReportsPlanPriceStateAndNextBillingDate()
    {
        var fake = new FakeMaxioClient();
        using var factory = CreateFactory(fake);
        var client = CreateClient(factory);
        SetToken(client);

        var first = await PostSubscribeAsync(client, "pro-plan");
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        var created = (await first.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!.Subscription;
        Assert.AreEqual("pro-plan", created.PlanHandle);
        Assert.AreEqual(299m, created.Price);
        Assert.AreEqual("active", created.State);
        Assert.IsNotNull(created.NextBillingDate);
        Assert.IsFalse(created.AlreadySubscribed);

        var second = await PostSubscribeAsync(client, "pro-plan");
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var replay = (await second.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!.Subscription;
        Assert.AreEqual(created.Id, replay.Id);
        Assert.IsTrue(replay.AlreadySubscribed);
        Assert.AreEqual(1, fake.CustomerCreations);
        Assert.AreEqual(1, fake.SubscriptionCreations);
    }

    [TestMethod]
    public async Task Subscribe_RecoversFromConcurrentCreateWithSameReference()
    {
        var fake = new FakeMaxioClient { RejectNextCreateAsDuplicate = true };
        using var factory = CreateFactory(fake);
        var client = CreateClient(factory);
        SetToken(client);

        var response = await PostSubscribeAsync(client, "pro-plan");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var model = (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();
        Assert.IsTrue(model!.Subscription.AlreadySubscribed);
        Assert.AreEqual(1, fake.SubscriptionCreations);
    }

    [TestMethod]
    public async Task GetMySubscriptions_ReturnsOnlyTheCurrentUsersSubscriptions()
    {
        var fake = new FakeMaxioClient();
        using var factory = CreateFactory(fake);
        var client = CreateClient(factory);
        SetToken(client);

        var response = await client.GetAsync("api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var empty = (await response.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>();
        Assert.AreEqual(0, empty!.Subscriptions.Count);

        await PostSubscribeAsync(client, "basic-plan");

        response = await client.GetAsync("api/my-subscriptions");
        var mine = (await response.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>();
        Assert.AreEqual(1, mine!.Subscriptions.Count);
        Assert.AreEqual("basic-plan", mine.Subscriptions[0].PlanHandle);
        Assert.AreEqual(29m, mine.Subscriptions[0].Price);
    }

    [TestMethod]
    public async Task Subscribe_ReturnsNotFoundForPlanOutsideConfiguredFamily()
    {
        using var factory = CreateFactory(new FakeMaxioClient());
        var client = CreateClient(factory);
        SetToken(client);

        var response = await PostSubscribeAsync(client, "unknown-plan");

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionEndpoints_RequireAuthentication()
    {
        using var factory = CreateFactory(new FakeMaxioClient());
        var client = CreateClient(factory);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await PostSubscribeAsync(client, "pro-plan")).StatusCode);
    }

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        // The app redirects HTTP to HTTPS; HttpClient drops the Authorization
        // header on that redirect, so start on the HTTPS base address.
        client.BaseAddress = new Uri("https://localhost");
        return client;
    }

    private static Task<HttpResponseMessage> PostSubscribeAsync(HttpClient client, string planHandle) =>
        client.PostAsync(
            "api/subscriptions",
            new StringContent($"{{\"planHandle\":\"{planHandle}\"}}", Encoding.UTF8, "application/json"));

    private static void SetToken(HttpClient client) =>
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

    private static WebApplicationFactory<Program> CreateFactory(FakeMaxioClient fake) =>
        new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    // Non-secret test placeholders; the real client is replaced below.
                    ["Maxio:ApiKey"] = "test-key",
                    ["Maxio:Subdomain"] = "test-site",
                    ["Maxio:ProductFamilyHandle"] = "test-family"
                }));
                builder.ConfigureTestServices(services => services.AddSingleton<IMaxioClient>(fake));
            });
}
