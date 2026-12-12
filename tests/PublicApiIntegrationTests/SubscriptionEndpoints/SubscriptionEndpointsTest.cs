using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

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
                // Replace the transport under the SDK's own named HttpClient: no real Maxio traffic.
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => _maxio)));
    }

    [TestCleanup]
    public void Cleanup() => _factory.Dispose();

    private HttpClient Client(string? token = null)
    {
        var client = _factory.CreateClient();
        if (token is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string? plan) =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle = plan });

    [TestMethod]
    public async Task EndpointsRequireAToken()
    {
        var client = Client();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe(client, "pro")).StatusCode);
    }

    [TestMethod]
    public async Task ListsOfferedPlansCheapestFirstAndHidesArchived()
    {
        _maxio.Products.Add(FakeMaxio.Product(3, "legacy", "Legacy", 100, archived: true));
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<ListSubscriptionPlansResponse>(Json);
        CollectionAssert.AreEqual(new[] { "basic", "pro" }, body!.Plans.Select(p => p.Handle).ToArray());
        Assert.AreEqual(299m, body.Plans[1].Price);
        Assert.AreEqual("month", body.Plans[1].IntervalUnit);
        Assert.IsFalse(body.Truncated);
    }

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndSubscriptionThenRepeatReturnsTheSameOne()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());

        var first = await Subscribe(client, "pro");
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        var created = await first.Content.ReadFromJsonAsync<CreateSubscriptionResponse>(Json);
        Assert.IsTrue(created!.Created);
        Assert.AreEqual("pro", created.Subscription.PlanHandle);
        Assert.AreEqual(29900, created.Subscription.PriceInCents);
        Assert.AreEqual("active", created.Subscription.State);
        Assert.IsNotNull(created.Subscription.NextBillingDate);

        var repeat = await Subscribe(client, "pro");
        Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode);
        var again = await repeat.Content.ReadFromJsonAsync<CreateSubscriptionResponse>(Json);
        Assert.IsFalse(again!.Created);
        Assert.AreEqual(created.Subscription.SubscriptionId, again.Subscription.SubscriptionId);

        Assert.AreEqual(1, _maxio.CustomerCreates);
        Assert.AreEqual(1, _maxio.SubscriptionCreates);

        var sent = JsonDocument.Parse(_maxio.SubscriptionCreateBodies.Single()).RootElement.GetProperty("subscription");
        Assert.AreEqual("pro", sent.GetProperty("product_handle").GetString());
        Assert.AreEqual("eshop:demouser@microsoft.com:pro", sent.GetProperty("reference").GetString());
        Assert.AreEqual("remittance", sent.GetProperty("payment_collection_method").GetString());
    }

    [TestMethod]
    public async Task StatementBasedSitesSubscribeWithInvoiceCollectionAndTheSiteIsReadOnce()
    {
        _maxio.RelationshipInvoicing = false;

        await Subscribe(Client(ApiTokenHelper.GetNormalUserToken()), "pro");
        await Subscribe(Client(ApiTokenHelper.GetAdminUserToken()), "basic");

        Assert.AreEqual(2, _maxio.SubscriptionCreateBodies.Count);
        foreach (var body in _maxio.SubscriptionCreateBodies)
        {
            var sent = JsonDocument.Parse(body).RootElement.GetProperty("subscription");
            Assert.AreEqual("invoice", sent.GetProperty("payment_collection_method").GetString());
        }
        Assert.AreEqual(1, _maxio.SiteReads);
    }

    [TestMethod]
    public async Task UnknownSiteArchitectureFailsClosedWithoutWritingAnything()
    {
        _maxio.RelationshipInvoicing = null;

        var response = await Subscribe(Client(ApiTokenHelper.GetNormalUserToken()), "pro");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.AreEqual(0, _maxio.CustomerCreates);
        Assert.AreEqual(0, _maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task ConcurrentSubscribesConvergeOnOneSubscriptionAndAllSucceed()
    {
        _maxio.CreateDelay = TimeSpan.FromMilliseconds(200);
        var client = Client(ApiTokenHelper.GetNormalUserToken());

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Subscribe(client, "basic")));

        Assert.IsTrue(responses.All(r => r.IsSuccessStatusCode), string.Join(",", responses.Select(r => (int)r.StatusCode)));
        var ids = await Task.WhenAll(responses.Select(async r =>
            (await r.Content.ReadFromJsonAsync<CreateSubscriptionResponse>(Json))!.Subscription.SubscriptionId));
        Assert.AreEqual(1, ids.Distinct().Count());
        Assert.AreEqual(1, _maxio.CustomerCreates);
        Assert.AreEqual(1, _maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task DroppedConnectionAfterTheWriteLandedIsReportedAsSuccess()
    {
        _maxio.DropNextSubscriptionCreateAfterApplying = true;
        var client = Client(ApiTokenHelper.GetNormalUserToken());

        var response = await Subscribe(client, "pro");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>(Json);
        Assert.AreEqual("pro", body!.Subscription.PlanHandle);
        Assert.AreEqual(1, _maxio.SubscriptionCreates); // the POST is never resent by the SDK
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task PlanNotOfferedIsRejectedBeforeAnyMaxioWrite()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());

        var unknown = await Subscribe(client, "api-call");
        var missing = await Subscribe(client, null);

        Assert.AreEqual(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.AreEqual(0, _maxio.CustomerCreates);
        Assert.AreEqual(0, _maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task ProviderRefusalIsReturnedAs422WithItsMessages()
    {
        _maxio.RejectSubscriptionCreateWith = new[] { "No payment method was on file" };
        var response = await Subscribe(Client(ApiTokenHelper.GetNormalUserToken()), "pro");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        StringAssert.Contains(text, "No payment method was on file");
        Assert.IsFalse(text.Contains("MaxioAdvancedBilling"), "SDK internals must not leak to callers");
    }

    [TestMethod]
    public async Task MySubscriptionsIsEmptyForANewShopperAndNeverCreatesACustomer()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/my-subscriptions");

        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<ListMySubscriptionsResponse>(Json);
        Assert.AreEqual(0, body!.Subscriptions.Count);
        Assert.AreEqual(0, _maxio.CustomerCreates);
    }

    [TestMethod]
    public async Task MySubscriptionsShowsOnlyTheCallersSubscriptions()
    {
        await Subscribe(Client(ApiTokenHelper.GetNormalUserToken()), "pro");
        await Subscribe(Client(ApiTokenHelper.GetAdminUserToken()), "basic");

        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/my-subscriptions");

        var body = await response.Content.ReadFromJsonAsync<ListMySubscriptionsResponse>(Json);
        Assert.AreEqual(1, body!.Subscriptions.Count);
        Assert.AreEqual("pro", body.Subscriptions[0].PlanHandle);
        Assert.AreEqual("USD", body.Subscriptions[0].Currency);
    }
}
