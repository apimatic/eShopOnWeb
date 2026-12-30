using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// End-to-end tests of the subscription endpoints: real PublicApi pipeline, real SDK client, with the
/// SDK's HTTP transport replaced by <see cref="FakeMaxio"/> (no traffic reaches Maxio).
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private FakeMaxio _maxio = null!;
    private WebApplicationFactory<Program> _factory = null!;

    [TestInitialize]
    public void Setup()
    {
        _maxio = new FakeMaxio();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => _maxio)));
    }

    [TestCleanup]
    public void Cleanup() => _factory.Dispose();

    private HttpClient ClientFor(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string plan) =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle = plan });

    private static async Task<T> Read<T>(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<T>(Json))!;

    [TestMethod]
    public async Task RequiresAuthentication()
    {
        var client = _factory.CreateClient();

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe(client, "pro-plan")).StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsOnlyNonArchivedPlansOfTheConfiguredFamilyThroughTheBaseUrlOverride()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var model = await Read<ListSubscriptionPlansResponse>(response);
        CollectionAssert.AreEquivalent(new[] { "pro-plan", "basic-plan" }, model.Plans.Select(p => p.Handle).ToArray());
        Assert.AreEqual(299m, model.Plans.Single(p => p.Handle == "pro-plan").Price);
        Assert.IsFalse(model.Truncated);
        Assert.IsTrue(_maxio.Requests.All(r => r.Host == "maxio-fake.invalid"), "Maxio:BaseUrl must be used verbatim");
    }

    [TestMethod]
    public async Task SubscribeCreatesOneCustomerAndOneActiveSubscriptionUnderConcurrentRepeats()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Subscribe(client, "pro-plan")));

        Assert.IsTrue(responses.All(r => r.IsSuccessStatusCode), "every caller gets the success");
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        var bodies = await Task.WhenAll(responses.Select(Read<SubscriptionResponse>));
        Assert.AreEqual(1, bodies.Select(b => b.Subscription.SubscriptionId).Distinct().Count());
        Assert.AreEqual(1, _maxio.CustomerCreates);
        Assert.AreEqual(1, _maxio.SubscriptionCreates);
        Assert.AreEqual("remittance", _maxio.LastCollectionMethod);

        var subscription = bodies[0].Subscription;
        Assert.AreEqual("pro-plan", subscription.PlanHandle);
        Assert.AreEqual("active", subscription.State);
        Assert.IsTrue(subscription.IsActive);
        Assert.AreEqual(29900, subscription.PriceInCents);
        Assert.IsNotNull(subscription.NextBillingAt);

        var mine = await Read<ListMySubscriptionsResponse>(await client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(subscription.SubscriptionId, mine.Subscriptions.Single().SubscriptionId);
    }

    [TestMethod]
    public async Task SubscribeSettlesADroppedConnectionAgainstMaxiosRecord()
    {
        _maxio.DropConnectionAfterNextSubscriptionCreate = true;
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await Subscribe(client, "pro-plan");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("pro-plan", (await Read<SubscriptionResponse>(response)).Subscription.PlanHandle);
        Assert.AreEqual(1, _maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task SubscribeRejectsAPlanOutsideTheFamilyWithoutWriting()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());

        Assert.AreEqual(HttpStatusCode.BadRequest, (await Subscribe(client, "old-plan")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Subscribe(client, "")).StatusCode);
        Assert.AreEqual(0, _maxio.CustomerCreates);
        Assert.AreEqual(0, _maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task SwitchMovesTheSubscriptionToTheNewPlanOnce()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var id = (await Read<SubscriptionResponse>(await Subscribe(client, "pro-plan"))).Subscription.SubscriptionId;

        var responses = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ =>
            client.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = "basic-plan" })));

        Assert.IsTrue(responses.All(r => r.StatusCode == HttpStatusCode.OK));
        var switched = (await Read<SubscriptionResponse>(responses[0])).Subscription;
        Assert.AreEqual(id, switched.SubscriptionId);
        Assert.AreEqual("basic-plan", switched.PlanHandle);
        Assert.AreEqual(2900, switched.PriceInCents);
        Assert.AreEqual(1, _maxio.SubscriptionUpdates);
    }

    [TestMethod]
    public async Task CancelEndsTheSubscriptionAndIsIdempotent()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var id = (await Read<SubscriptionResponse>(await Subscribe(client, "pro-plan"))).Subscription.SubscriptionId;

        var first = await client.PostAsync($"api/subscriptions/{id}/cancel", null);
        var again = await client.PostAsync($"api/subscriptions/{id}/cancel", null);

        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        var canceled = (await Read<SubscriptionResponse>(again)).Subscription;
        Assert.AreEqual("canceled", canceled.State);
        Assert.IsFalse(canceled.IsActive);
        Assert.IsNull(canceled.NextBillingAt);
        Assert.AreEqual(1, _maxio.SubscriptionCancels);

        var switchAfterCancel = await client.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = "basic-plan" });
        Assert.AreEqual(HttpStatusCode.Conflict, switchAfterCancel.StatusCode);
    }

    [TestMethod]
    public async Task AShopperCannotTouchAnotherShoppersSubscription()
    {
        var owner = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var id = (await Read<SubscriptionResponse>(await Subscribe(owner, "pro-plan"))).Subscription.SubscriptionId;
        var other = ClientFor(ApiTokenHelper.GetAdminUserToken());

        Assert.AreEqual(HttpStatusCode.NotFound, (await other.PostAsync($"api/subscriptions/{id}/cancel", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound,
            (await other.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = "basic-plan" })).StatusCode);
        Assert.AreEqual(0, _maxio.SubscriptionCancels);
        Assert.AreEqual(0, _maxio.SubscriptionUpdates);
        Assert.AreEqual(0, (await Read<ListMySubscriptionsResponse>(await other.GetAsync("api/my-subscriptions"))).Subscriptions.Count);
    }

    [TestMethod]
    public async Task AnUnreachableProviderIsAGatewayErrorNotAnInternalError()
    {
        _maxio.Unreachable = true;

        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.IsFalse(text.Contains("maxio-fake.invalid"), "no provider URL leaks to the caller");
    }

    [TestMethod]
    public async Task AMisconfiguredProductFamilyIsAGatewayError()
    {
        _maxio.FamilyHandle = "some-other-family";

        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
    }
}
