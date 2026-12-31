using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private const string CreateCustomerCall = "POST /customers.json";
    private const string CreateSubscriptionCall = "POST /subscriptions.json";

    private readonly FakeMaxio _maxio = new();
    private readonly AdjustableClock _clock = new();
    private WebApplicationFactory<Program> _application = default!;
    private HttpClient _client = default!;

    [TestInitialize]
    public void Initialize()
    {
        // Each test gets its own claim store: in-memory databases are shared by name across hosts.
        var database = Guid.NewGuid().ToString();
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => _maxio);
            services.AddSingleton<TimeProvider>(_clock);

            var options = services.Single(s => s.ServiceType == typeof(DbContextOptions<CatalogContext>));
            services.Remove(options);
            services.AddDbContext<CatalogContext>(o => o.UseInMemoryDatabase(database));
        }));
        _client = _application.CreateClient();
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresABearerToken(string method, string path)
    {
        _client.DefaultRequestHeaders.Authorization = null;

        var response = await _client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = method == "POST" ? JsonContent.Create(new { planHandle = "eshop-pro" }) : null
        });

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsPlansFromTheProductFamily()
    {
        var body = await ReadJson(await _client.GetAsync("api/subscription-plans"));

        var plans = body.GetProperty("plans").EnumerateArray().ToList();
        CollectionAssert.AreEqual(new[] { "basic-plan", "eshop-pro" },
            plans.Select(p => p.GetProperty("handle").GetString()).ToArray());
        Assert.AreEqual(299m, plans[1].GetProperty("price").GetDecimal());
        Assert.IsFalse(body.GetProperty("truncated").GetBoolean());
    }

    [TestMethod]
    public async Task SubscribesOnceAndConfirmsPlanPriceStateAndNextBillingDate()
    {
        var first = await Subscribe("eshop-pro");
        var second = await Subscribe("ESHOP-PRO");

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);

        var subscription = (await ReadJson(first)).GetProperty("subscription");
        Assert.AreEqual("eshop-pro", subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual(29900, subscription.GetProperty("priceInCents").GetInt32());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(2030, subscription.GetProperty("nextBillingDate").GetDateTimeOffset().Year);
        Assert.IsTrue((await ReadJson(second)).GetProperty("alreadySubscribed").GetBoolean());

        Assert.AreEqual(1, _maxio.Count(CreateCustomerCall));
        Assert.AreEqual(1, _maxio.Count(CreateSubscriptionCall));

        var mine = await ReadJson(await _client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(1, mine.GetProperty("subscriptions").GetArrayLength());
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        _maxio.CreateDelay = TimeSpan.FromMilliseconds(300);

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Subscribe("eshop-pro")));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.IsTrue(responses.All(r => r.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK or HttpStatusCode.Conflict));
        Assert.AreEqual(1, _maxio.Count(CreateCustomerCall));
        Assert.AreEqual(1, _maxio.Count(CreateSubscriptionCall));
    }

    [TestMethod]
    public async Task ReadingSubscriptionsNeverCreatesACustomer()
    {
        var body = await ReadJson(await _client.GetAsync("api/my-subscriptions"));

        Assert.AreEqual(0, body.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(0, _maxio.Count(CreateCustomerCall));
    }

    [TestMethod]
    public async Task RejectsAPlanTheCatalogDoesNotOfferWithoutWriting()
    {
        var response = await Subscribe("not-a-plan");

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.AreEqual(0, _maxio.Count(CreateCustomerCall));
        Assert.AreEqual(0, _maxio.Count(CreateSubscriptionCall));
    }

    [TestMethod]
    public async Task ReturnsTheProvidersReasonAndAllowsARetryWhenSubscriptionIsRefused()
    {
        _maxio.SubscriptionFault = Fault.Refuse;
        var refused = await Subscribe("eshop-pro");

        _maxio.SubscriptionFault = Fault.None;
        var retried = await Subscribe("eshop-pro");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        StringAssert.Contains(await refused.Content.ReadAsStringAsync(), "A payment method is required");
        Assert.AreEqual(HttpStatusCode.Created, retried.StatusCode);
    }

    [TestMethod]
    public async Task SettlesASubscriptionCreatedBeforeTheConnectionDropped()
    {
        _maxio.SubscriptionFault = Fault.DropAfterWrite;

        var response = await Subscribe("eshop-pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, _maxio.Count(CreateSubscriptionCall));
        Assert.AreEqual(1, _maxio.Count("GET /subscriptions/lookup.json"));
    }

    [TestMethod]
    public async Task HoldsBackARetryWhileASubscriptionOutcomeIsUnknown()
    {
        _maxio.SubscriptionFault = Fault.DropBeforeWrite;
        var unknown = await Subscribe("eshop-pro");

        _maxio.SubscriptionFault = Fault.None;
        var tooSoon = await Subscribe("eshop-pro");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, unknown.StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, tooSoon.StatusCode);
        Assert.AreEqual(1, _maxio.Count(CreateSubscriptionCall));

        _clock.Advance(TimeSpan.FromMinutes(4));
        var later = await Subscribe("eshop-pro");

        Assert.AreEqual(HttpStatusCode.Created, later.StatusCode);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task SettlesACustomerCreatedBeforeTheConnectionDropped()
    {
        _maxio.CustomerFault = Fault.DropAfterWrite;

        var response = await Subscribe("eshop-pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, _maxio.Count(CreateCustomerCall));
        Assert.AreEqual(1, _maxio.Customers.Count);
    }

    [TestMethod]
    public async Task HoldsBackARetryWhileACustomerOutcomeIsUnknown()
    {
        _maxio.CustomerFault = Fault.DropBeforeWrite;
        var unknown = await Subscribe("eshop-pro");

        _maxio.CustomerFault = Fault.None;
        var tooSoon = await Subscribe("eshop-pro");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, unknown.StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, tooSoon.StatusCode);
        Assert.AreEqual(1, _maxio.Count(CreateCustomerCall));

        _clock.Advance(TimeSpan.FromMinutes(4));
        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe("eshop-pro")).StatusCode);
    }

    [TestMethod]
    public async Task SubscribesAgainAfterAnEarlierSubscriptionWasCanceled()
    {
        await Subscribe("eshop-pro");
        _maxio.Subscriptions[0] = _maxio.Subscriptions[0] with { State = "canceled" };

        var response = await Subscribe("eshop-pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(2, _maxio.Subscriptions.Count);
        Assert.AreEqual(1, _maxio.Customers.Count);
    }

    [TestMethod]
    public async Task DoesNotPassTheProvidersAuthenticationFailureToTheCaller()
    {
        _maxio.FailEverythingWith = HttpStatusCode.Unauthorized;

        var response = await _client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
    }

    private Task<HttpResponseMessage> Subscribe(string planHandle) =>
        _client.PostAsJsonAsync("api/subscriptions", new { planHandle });

    private static async Task<JsonElement> ReadJson(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>();

    private class AdjustableClock : TimeProvider
    {
        private TimeSpan _offset;

        public void Advance(TimeSpan by) => _offset += by;

        // Only the date moves; timers still run on real time.
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + _offset;
    }
}
