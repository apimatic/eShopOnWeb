using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private FakeMaxio _maxio = null!;
    private WebApplicationFactory<Program> _application = null!;

    [TestInitialize]
    public void Initialize()
    {
        _maxio = new FakeMaxio();
        // The in-memory database is shared by name across hosts, so each test subscribes as a shopper of its own.
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => _maxio)));
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    private HttpClient NewClient(bool authenticated = true)
    {
        // https, so that no redirect drops the Authorization header
        var client = _application.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (authenticated)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
                ApiTokenHelper.CreateToken($"{Guid.NewGuid():N}@example.com", Array.Empty<string>()));
        }

        return client;
    }

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string body = """{"planHandle":"pro"}""") =>
        client.PostAsync("api/subscriptions", new StringContent(body, Encoding.UTF8, "application/json"));

    private static async Task<SubscriptionDto> ReadSubscription(HttpResponseMessage response) =>
        (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!.Subscription!;

    [TestMethod]
    public async Task ReturnsNotAuthorizedWithoutToken()
    {
        var client = NewClient(authenticated: false);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe(client)).StatusCode);
    }

    [TestMethod]
    public async Task ListsPlans()
    {
        var json = await NewClient().GetStringAsync("api/subscription-plans");

        var plan = json.FromJson<ListSubscriptionPlansResponse>()!.SubscriptionPlans.Single();
        Assert.AreEqual("pro", plan.Handle);
        Assert.AreEqual(299m, plan.Price);
        Assert.AreEqual("month", plan.IntervalUnit);
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsItInMySubscriptions()
    {
        var client = NewClient();

        var first = await Subscribe(client);
        var second = await Subscribe(client);

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var subscription = await ReadSubscription(first);
        Assert.AreEqual("Pro Plan", subscription.PlanName);
        Assert.AreEqual(299m, subscription.Price);
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual(new DateTimeOffset(2030, 2, 1, 0, 0, 0, TimeSpan.Zero), subscription.NextBillingAt);
        Assert.AreEqual(subscription.Id, (await ReadSubscription(second)).Id);

        var mine = (await client.GetStringAsync("api/my-subscriptions")).FromJson<ListMySubscriptionsResponse>()!.Subscriptions;
        Assert.AreEqual(subscription.Id, mine.Single().Id);

        var others = (await NewClient().GetStringAsync("api/my-subscriptions")).FromJson<ListMySubscriptionsResponse>()!.Subscriptions;
        Assert.AreEqual(0, others.Count);
    }

    [TestMethod]
    public async Task CreatesOneSubscriptionForConcurrentRequests()
    {
        var client = NewClient();

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Subscribe(client)));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(7, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, _maxio.CustomerCount);
        Assert.AreEqual(1, _maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task ConfirmsSubscriptionWhenConnectionDropsAfterCreate()
    {
        _maxio.DropNextCreate = true;

        var response = await Subscribe(NewClient());

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, _maxio.SubscriptionCount);
    }

    [DataTestMethod]
    [DataRow("""{}""", HttpStatusCode.BadRequest)]
    [DataRow("""{"planHandle":""", HttpStatusCode.BadRequest)]
    [DataRow("""{"planHandle":"not-offered"}""", HttpStatusCode.NotFound)]
    public async Task RefusesUnsuitableRequest(string body, HttpStatusCode expected)
    {
        var response = await Subscribe(NewClient(), body);

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _maxio.CustomerCount);
    }
}
