using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionPlanEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxio _maxio = new();
    private WebApplicationFactory<Program> _application = null!;

    [TestInitialize]
    public void Initialize()
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            // Overrides everything, so that a developer's own Maxio settings are never used by tests.
            services.Configure<MaxioOptions>(options =>
            {
                options.ApiKey = "test-key";
                options.Subdomain = "test-site";
                options.ProductFamilyHandle = "test-family";
                options.BaseUrl = null;
            });
            services.AddHttpClient<ISubscriptionBillingGateway, MaxioBillingGateway>().ConfigurePrimaryHttpMessageHandler(() => _maxio);
        }));
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    private HttpClient CreateClient(string? token)
    {
        var client = _application.CreateClient(new WebApplicationFactoryClientOptions
        {
            // Avoids HTTPS redirection, which would drop the Authorization header.
            BaseAddress = new Uri("https://localhost")
        });
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return client;
    }

    private static Task<HttpResponseMessage> SubscribeAsync(HttpClient client, string? planHandle) =>
        client.PostAsJsonAsync("api/subscriptions", new CreateSubscriptionRequest { PlanHandle = planHandle });

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response) =>
        (await response.Content.ReadAsStringAsync()).FromJson<T>()!;

    [TestMethod]
    public async Task RequiresToken()
    {
        var client = CreateClient(token: null);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync(client, "gold")).StatusCode);
    }

    [TestMethod]
    public async Task ListsPlans()
    {
        var response = await CreateClient(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var gold = (await ReadAsync<ListSubscriptionPlansResponse>(response)).SubscriptionPlans.Single(p => p.Handle == "gold");
        Assert.AreEqual(299m, gold.Price);
        Assert.AreEqual("USD", gold.Currency);
        Assert.AreEqual("month", gold.BillingIntervalUnit);
    }

    [TestMethod]
    public async Task SubscribesAndShowsSubscriptionOnlyToItsOwner()
    {
        var client = CreateClient(ApiTokenHelper.GetNormalUserToken());

        var created = await SubscribeAsync(client, "gold");

        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var subscription = (await ReadAsync<CreateSubscriptionResponse>(created)).Subscription;
        Assert.AreEqual("gold", subscription.PlanHandle);
        Assert.AreEqual(299m, subscription.Price);
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual(new DateTimeOffset(2030, 2, 1, 0, 0, 0, TimeSpan.Zero), subscription.NextBillingDate);

        var mine = await ReadAsync<ListMySubscriptionsResponse>(await client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(subscription.Id, mine.Subscriptions.Single().Id);

        var other = CreateClient(ApiTokenHelper.GetAdminUserToken());
        var theirs = await ReadAsync<ListMySubscriptionsResponse>(await other.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(0, theirs.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        var client = CreateClient(ApiTokenHelper.GetNormalUserToken());

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => SubscribeAsync(client, "gold")));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(7, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        var bodies = await Task.WhenAll(responses.Select(ReadAsync<CreateSubscriptionResponse>));
        Assert.AreEqual(1, bodies.Select(b => b.Subscription.Id).Distinct().Count());
        Assert.IsTrue(bodies.All(b => b.Subscription.State == "active" && b.Subscription.NextBillingDate is not null));
        Assert.AreEqual(1, _maxio.CustomerCount);
        Assert.AreEqual(1, _maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task CanSubscribeAgainAfterCancellation()
    {
        var client = CreateClient(ApiTokenHelper.GetNormalUserToken());
        await SubscribeAsync(client, "gold");
        _maxio.CancelAll();

        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync(client, "gold")).StatusCode);

        var mine = await ReadAsync<ListMySubscriptionsResponse>(await client.GetAsync("api/my-subscriptions"));
        CollectionAssert.AreEqual(new[] { "active", "canceled" }, mine.Subscriptions.Select(s => s.State).ToArray());
        Assert.IsNull(mine.Subscriptions[1].NextBillingDate);
    }

    [TestMethod]
    [DataRow(null, HttpStatusCode.BadRequest)]
    [DataRow(" ", HttpStatusCode.BadRequest)]
    [DataRow("unknown", HttpStatusCode.NotFound)]
    [DataRow("card-only", HttpStatusCode.UnprocessableEntity)]
    public async Task RefusesInvalidPlans(string? planHandle, HttpStatusCode expected)
    {
        var response = await SubscribeAsync(CreateClient(ApiTokenHelper.GetNormalUserToken()), planHandle);

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _maxio.CustomerCount);
    }

    [TestMethod]
    public async Task RefusesMalformedBody()
    {
        var response = await CreateClient(ApiTokenHelper.GetNormalUserToken())
            .PostAsync("api/subscriptions", new StringContent("{", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ReportsMaxioOutageAsServiceUnavailable()
    {
        _maxio.IsDown = true;

        var response = await CreateClient(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }
}
