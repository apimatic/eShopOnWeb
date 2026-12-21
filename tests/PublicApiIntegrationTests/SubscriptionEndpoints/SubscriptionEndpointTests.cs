using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    private StubMaxioHandler _maxio = null!;
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        _maxio = new StubMaxioHandler();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Maxio:ApiKey"] = "stub-api-key",
                    ["Maxio:BaseUrl"] = "https://maxio.invalid/api/",
                    ["Maxio:ProductFamilyHandle"] = "stub-family"
                }));

            builder.ConfigureServices(services => services
                .AddHttpClient<MaxioClient>()
                .ConfigurePrimaryHttpMessageHandler(() => _maxio));
        });
        // The app redirects HTTP to HTTPS; TestServer accepts HTTPS directly, so use
        // an HTTPS base address to avoid the redirect stripping the bearer header.
        _factory.ClientOptions.BaseAddress = new Uri("https://localhost");
        _client = _factory.CreateClient();
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    [TestMethod]
    public async Task PlansRequireJwtAuthentication()
    {
        var response = await _client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsPlansFromConfiguredFamilyUsingBaseUrlOverride()
    {
        Authorize(ApiTokenHelper.GetNormalUserToken());

        var response = await _client.GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>();

        Assert.AreEqual(2, model!.Plans.Count);
        Assert.IsTrue(model.Plans.Any(p => p.Handle == "pro-plan" && p.PriceCents == 29900));
        Assert.IsTrue(_maxio.RequestUris.TrueForAll(uri => uri.StartsWith("https://maxio.invalid/api/", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task SubscribeIsIdempotentAndReportsPlanPriceStateAndNextBillingDate()
    {
        Authorize(ApiTokenHelper.GetNormalUserToken());
        var body = JsonSerializer.Serialize(new { planHandle = "pro-plan" });

        var first = await PostSubscription(body);
        var second = await PostSubscription(body);

        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var firstModel = (await first.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        var secondModel = (await second.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        Assert.AreEqual(firstModel.Subscription.Id, secondModel.Subscription.Id);
        Assert.AreEqual(1, _maxio.CustomerCreates);
        Assert.AreEqual(1, _maxio.SubscriptionCreates);
        Assert.AreEqual("pro-plan", firstModel.Subscription.PlanHandle);
        Assert.AreEqual(29900, firstModel.Subscription.PriceCents);
        Assert.AreEqual("active", firstModel.Subscription.State);
        Assert.IsNotNull(firstModel.Subscription.NextBillingAt);

        var mine = await _client.GetAsync("api/my-subscriptions");
        mine.EnsureSuccessStatusCode();
        var mineModel = (await mine.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>()!;
        Assert.AreEqual(1, mineModel.Subscriptions.Count);
        Assert.AreEqual(firstModel.Subscription.Id, mineModel.Subscriptions[0].Id);
    }

    [TestMethod]
    public async Task SubscriptionsAreScopedToTheTokenIdentity()
    {
        Authorize(ApiTokenHelper.GetNormalUserToken());
        await PostSubscription(JsonSerializer.Serialize(new { planHandle = "basic-plan" }));

        Authorize(ApiTokenHelper.GetAdminUserToken());
        var adminSubscribe = await PostSubscription(JsonSerializer.Serialize(new { planHandle = "pro-plan" }));
        adminSubscribe.EnsureSuccessStatusCode();
        var adminMine = (await (await _client.GetAsync("api/my-subscriptions")).Content.ReadAsStringAsync())
            .FromJson<ListMySubscriptionsResponse>()!;

        Assert.AreEqual(2, _maxio.CustomerCreates);
        Assert.AreEqual(2, _maxio.SubscriptionCreates);
        Assert.AreEqual(1, adminMine.Subscriptions.Count);
        Assert.AreEqual("pro-plan", adminMine.Subscriptions[0].PlanHandle);
    }

    [TestMethod]
    public async Task MySubscriptionsIsEmptyBeforeSubscribing()
    {
        Authorize(ApiTokenHelper.GetNormalUserToken());

        var response = await _client.GetAsync("api/my-subscriptions");
        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>()!;

        Assert.AreEqual(0, model.Subscriptions.Count);
        Assert.AreEqual(0, _maxio.CustomerCreates);
    }

    [TestMethod]
    public async Task UnknownPlanReturnsNotFound()
    {
        Authorize(ApiTokenHelper.GetNormalUserToken());

        var response = await PostSubscription(JsonSerializer.Serialize(new { planHandle = "not-a-plan" }));

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.AreEqual(0, _maxio.SubscriptionCreates);
    }

    private void Authorize(string token) =>
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

    private Task<HttpResponseMessage> PostSubscription(string json) =>
        _client.PostAsync("api/subscriptions", new StringContent(json, Encoding.UTF8, "application/json"));
}
