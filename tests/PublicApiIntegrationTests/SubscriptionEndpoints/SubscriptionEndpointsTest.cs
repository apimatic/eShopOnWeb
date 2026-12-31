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
    private readonly FakeMaxioHandler _maxio = new();
    private WebApplicationFactory<Program> _application = null!;

    [TestInitialize]
    public void Initialize()
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                // Overrides whatever user-secrets holds on this machine: tests never reach a real site.
                services.PostConfigure<MaxioOptions>(options =>
                {
                    options.ApiKey = "test-key";
                    options.Subdomain = "test-site";
                    options.ProductFamilyHandle = "test-family";
                    options.BaseUrl = "https://maxio.invalid";
                });
                services.AddHttpClient<IBillingGateway, MaxioBillingGateway>()
                    .ConfigurePrimaryHttpMessageHandler(() => _maxio);
            }));
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    private HttpClient Client(bool authenticated = true)
    {
        // https so that no redirect (which would drop the Authorization header) is involved.
        var client = _application.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new System.Uri("https://localhost")
        });
        if (authenticated)
        {
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        }

        return client;
    }

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task RejectsAnonymousCallers()
    {
        var client = Client(authenticated: false);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await client.PostAsync("api/subscriptions", Body("""{"planHandle":"test-plan"}"""))).StatusCode);
        Assert.AreEqual(0, _maxio.CustomerCount);
    }

    [TestMethod]
    public async Task ListsPlans()
    {
        var response = await Client().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var plan = (await ReadAsync(response)).GetProperty("plans").EnumerateArray().Single();
        Assert.AreEqual("test-plan", plan.GetProperty("handle").GetString());
        Assert.AreEqual(15m, plan.GetProperty("price").GetDecimal());
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsTheSubscriptionOnTheAccount()
    {
        var client = Client();

        var first = await client.PostAsync("api/subscriptions", Body("""{"planHandle":"test-plan"}"""));
        var second = await client.PostAsync("api/subscriptions", Body("""{"planHandle":"test-plan"}"""));
        var mine = await ReadAsync(await client.GetAsync("api/my-subscriptions"));

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.IsTrue((await ReadAsync(second)).GetProperty("alreadySubscribed").GetBoolean());

        var subscription = mine.GetProperty("subscriptions").EnumerateArray().Single();
        Assert.AreEqual("test-plan", subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual(15m, subscription.GetProperty("price").GetDecimal());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(2030, subscription.GetProperty("nextBillingAt").GetDateTimeOffset().Year);
        Assert.AreEqual(1, _maxio.CustomerCount);
        Assert.AreEqual(1, _maxio.SubscriptionCount);
    }

    [TestMethod]
    [DataRow("{}", HttpStatusCode.BadRequest)]
    [DataRow("""{"planHandle":"no-such-plan"}""", HttpStatusCode.NotFound)]
    public async Task RejectsBadRequests(string body, HttpStatusCode expected)
    {
        var response = await Client().PostAsync("api/subscriptions", Body(body));

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _maxio.CustomerCount);
    }

    [TestMethod]
    public async Task ReportsABillingOutageAsServiceUnavailable()
    {
        _maxio.Down = true;

        var response = await Client().GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }
}
