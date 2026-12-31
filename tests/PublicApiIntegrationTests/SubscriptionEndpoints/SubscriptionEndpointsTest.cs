using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.IntegrationTests.Billing;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxio _maxio = new();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => _maxio)));
        // Straight to https: following the redirect from http would drop the bearer token.
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
    }

    [TestCleanup]
    public void Cleanup() => _factory.Dispose();

    private void SignIn() => _client.DefaultRequestHeaders.Authorization =
        new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

    private Task<HttpResponseMessage> SubscribeAsync(string json) =>
        _client.PostAsync("api/subscriptions", new StringContent(json, Encoding.UTF8, "application/json"));

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response) =>
        (await response.Content.ReadAsStringAsync()).FromJson<T>()!;

    [TestMethod]
    public async Task RequireAToken()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync("""{"planHandle":"pro"}""")).StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task LetAShopperBrowseSubscribeAndSeeTheSubscription()
    {
        SignIn();

        var plans = await ReadAsync<ListSubscriptionPlansResponse>(await _client.GetAsync("api/subscription-plans"));
        Assert.AreEqual(2, plans.SubscriptionPlans.Count);
        Assert.IsTrue(plans.IsComplete);
        Assert.AreEqual(299m, plans.SubscriptionPlans[0].Price);
        Assert.AreEqual("EUR", plans.SubscriptionPlans[0].Currency);

        var first = await SubscribeAsync("""{"planHandle":"pro"}""");
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        var created = await ReadAsync<CreateSubscriptionResponse>(first);

        var second = await SubscribeAsync("""{"planHandle":"pro"}""");
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.AreEqual(created.Subscription.Id, (await ReadAsync<CreateSubscriptionResponse>(second)).Subscription.Id);

        var mine = await ReadAsync<ListMySubscriptionsResponse>(await _client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(1, mine.Subscriptions.Count);
        Assert.AreEqual("active", mine.Subscriptions[0].State);
        Assert.IsNotNull(mine.Subscriptions[0].NextBillingDate);
    }

    [TestMethod]
    [DataRow("""{"planHandle":"nope"}""", HttpStatusCode.NotFound)]
    [DataRow("{}", HttpStatusCode.BadRequest)]
    [DataRow("{broken", HttpStatusCode.BadRequest)]
    public async Task RejectABadRequest(string json, HttpStatusCode expected)
    {
        SignIn();

        Assert.AreEqual(expected, (await SubscribeAsync(json)).StatusCode);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Unauthorized, HttpStatusCode.BadGateway)]
    [DataRow(HttpStatusCode.NotFound, HttpStatusCode.BadGateway)]
    public async Task DoNotPresentOurOwnMaxioTroubleAsTheShoppersFault(HttpStatusCode maxioStatus, HttpStatusCode expected)
    {
        SignIn();
        _maxio.Before = _ => FakeMaxio.Json(maxioStatus, "\"internal detail\"");

        var response = await _client.GetAsync("api/subscription-plans");

        Assert.AreEqual(expected, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.IsFalse(body.Contains("internal detail") || body.Contains("Maxio"), body);
    }
}
