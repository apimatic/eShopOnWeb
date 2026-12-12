using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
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
        // A fresh host per test: fresh in-process turns and plan cache, fresh fake provider.
        _maxio = new FakeMaxio();
        var maxio = _maxio;
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => maxio)));
    }

    [TestCleanup]
    public void Cleanup() => _factory.Dispose();

    private HttpClient Client(string? token)
    {
        var client = _factory.CreateClient();
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return client;
    }

    private static StringContent Subscribe(string? planHandle) =>
        new(JsonSerializer.Serialize(new { planHandle }), Encoding.UTF8, "application/json");

    private static async Task<JsonElement> Body(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task EndpointsRequireAJwt()
    {
        var client = Client(token: null);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions", Subscribe("pro"))).StatusCode);
    }

    [TestMethod]
    public async Task ListsThePlansOfTheConfiguredFamily()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await Body(response);
        var handles = body.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToArray();
        CollectionAssert.AreEqual(new[] { "carded", "basic", "pro" }, handles); // cheapest first
        Assert.AreEqual(299m, body.GetProperty("plans")[2].GetProperty("price").GetDecimal());
        Assert.IsFalse(body.GetProperty("truncated").GetBoolean());
    }

    [TestMethod]
    public async Task ConcurrentSubscribesConvergeOnOneCustomerAndOneSubscription()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());

        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => client.PostAsync("api/subscriptions", Subscribe("pro"))));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(3, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        var ids = (await Task.WhenAll(responses.Select(Body)))
            .Select(b => b.GetProperty("subscription").GetProperty("subscriptionId").GetInt32())
            .Distinct().ToArray();
        Assert.AreEqual(1, ids.Length);
        Assert.AreEqual(1, _maxio.CustomerCreates);
        Assert.AreEqual(1, _maxio.SubscriptionCreates);

        // A later repeat is still the same success, with no new write.
        var again = await client.PostAsync("api/subscriptions", Subscribe("pro"));
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.AreEqual(ids[0], (await Body(again)).GetProperty("subscription").GetProperty("subscriptionId").GetInt32());
        Assert.AreEqual(1, _maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task SubscribeReturnsPlanPriceStateAndNextBillingDate()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions", Subscribe("pro"));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var subscription = (await Body(response)).GetProperty("subscription");
        Assert.AreEqual("pro", subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual(299m, subscription.GetProperty("price").GetDecimal());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(DateTimeOffset.Parse("2027-01-12T10:00:00-05:00"), subscription.GetProperty("nextBillingAt").GetDateTimeOffset());

        // No card is collected: the shopper is subscribed as an invoice payer the site allows.
        StringAssert.Contains(_maxio.SubscriptionBodies.Single(), "\"payment_collection_method\":\"remittance\"");
        StringAssert.Contains(_maxio.SubscriptionBodies.Single(), "\"product_handle\":\"pro\"");
    }

    [TestMethod]
    public async Task StatementBasedSitesAreSentInvoiceCollection()
    {
        _maxio.RelationshipInvoicing = false;

        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions", Subscribe("basic"));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        StringAssert.Contains(_maxio.SubscriptionBodies.Single(), "\"payment_collection_method\":\"invoice\"");
    }

    [TestMethod]
    public async Task ADroppedCreateIsSettledByReadingTheProviderRecord()
    {
        _maxio.DropConnectionAfterNextSubscriptionCreate = true;
        var client = Client(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", Subscribe("basic"));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        Assert.AreEqual("basic", (await Body(response)).GetProperty("subscription").GetProperty("planHandle").GetString());
        Assert.AreEqual(1, _maxio.SubscriptionCreates); // the SDK did not resend the POST
    }

    [TestMethod]
    public async Task UnknownPlanIsRejectedBeforeAnyWrite()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions", Subscribe("gold"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains((await Body(response)).GetProperty("message").GetString(), "pro");
        Assert.AreEqual(0, _maxio.CustomerCreates);
        Assert.AreEqual(0, _maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task MissingPlanHandleIsABadRequest()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions", Subscribe(null));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task CardRequiredPlanIsRefusedBeforeAnyWrite()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions", Subscribe("carded"));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.AreEqual(0, _maxio.CustomerCreates);
    }

    [TestMethod]
    public async Task ProviderValidationErrorsReachTheCaller()
    {
        _maxio.RejectSubscriptionsWith = new[] { "No payment method was on file" };

        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions", Subscribe("pro"));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var errors = (await Body(response)).GetProperty("errors").EnumerateArray().Select(e => e.GetString()).ToArray();
        CollectionAssert.AreEqual(new[] { "No payment method was on file" }, errors);
    }

    [TestMethod]
    public async Task MySubscriptionsListsOnlyTheCallersSubscriptionsAndNeverCreatesACustomer()
    {
        var demo = Client(ApiTokenHelper.GetNormalUserToken());
        var admin = Client(ApiTokenHelper.GetAdminUserToken());

        var empty = await demo.GetAsync("api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.OK, empty.StatusCode);
        Assert.AreEqual(0, (await Body(empty)).GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(0, _maxio.CustomerCreates);

        await demo.PostAsync("api/subscriptions", Subscribe("pro"));
        await admin.PostAsync("api/subscriptions", Subscribe("basic"));

        var mine = (await Body(await demo.GetAsync("api/my-subscriptions"))).GetProperty("subscriptions");
        Assert.AreEqual(1, mine.GetArrayLength());
        Assert.AreEqual("pro", mine[0].GetProperty("planHandle").GetString());
    }
}
