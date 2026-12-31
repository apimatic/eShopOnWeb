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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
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
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                // Applied after configuration binding, so developer secrets never reach the tests.
                services.Configure<MaxioOptions>(options =>
                {
                    options.ApiKey = "test-key";
                    options.BaseUrl = "https://maxio.test";
                    options.ProductFamilyHandle = "test-family";
                });
                services.AddHttpClient<IBillingGateway, MaxioBillingGateway>()
                    .ConfigurePrimaryHttpMessageHandler(() => _maxio);
            }));
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    private HttpClient ShopperClient()
    {
        var client = _application.CreateClient(new WebApplicationFactoryClientOptions
        {
            // Keeps the bearer token when the host is configured to redirect to HTTPS.
            BaseAddress = new Uri("https://localhost")
        });
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task RequiresAToken()
    {
        var client = _application.CreateClient();

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await client.PostAsync("api/subscriptions", Json("""{"planHandle":"eshop-pro"}"""))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
    }

    [TestMethod]
    public async Task SubscribesAndShowsTheSubscriptionInTheAccount()
    {
        var client = ShopperClient();

        var plans = await ReadAsync(await client.GetAsync("api/subscription-plans"));
        Assert.AreEqual(2, plans.GetProperty("subscriptionPlans").GetArrayLength());

        var response = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"eshop-pro"}"""));
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var subscription = (await ReadAsync(response)).GetProperty("subscription");
        Assert.AreEqual("eshop-pro", subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual(299m, subscription.GetProperty("price").GetDecimal());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual("2030-01-01T00:00:00+00:00", subscription.GetProperty("nextBillingDate").GetString());

        var mine = await ReadAsync(await client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(1, mine.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual("eshop:demouser@microsoft.com", _maxio.Customers.Single().Reference);
    }

    [TestMethod]
    public async Task ConcurrentClicksCreateOneCustomerAndOneSubscription()
    {
        var client = ShopperClient();

        var responses = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => client.PostAsync("api/subscriptions", Json("""{"planHandle":"eshop-pro"}"""))));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(7, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [DataTestMethod]
    [DataRow("""{"planHandle":"missing"}""", HttpStatusCode.NotFound)]
    [DataRow("""{"planHandle":"card-plan"}""", HttpStatusCode.UnprocessableEntity)]
    [DataRow("""{"planHandle":""}""", HttpStatusCode.BadRequest)]
    [DataRow("{}", HttpStatusCode.BadRequest)]
    [DataRow("not json", HttpStatusCode.BadRequest)]
    public async Task RejectsRequestsThatCannotBeSubscribed(string body, HttpStatusCode expected)
    {
        var response = await ShopperClient().PostAsync("api/subscriptions", Json(body));

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ReportsABillingOutageWithoutDetails()
    {
        _maxio.Down = true;

        var response = await ShopperClient().GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "currently unavailable");
    }
}
