using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxio _maxio = new();
    private WebApplicationFactory<Program> _application = null!;

    [TestInitialize]
    public void Initialize()
    {
        _application = CreateApplication("test-key");
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    private WebApplicationFactory<Program> CreateApplication(string apiKey) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            // Overrides whatever user-secrets hold, so tests can never reach a real Maxio site.
            services.PostConfigure<MaxioSettings>(settings =>
            {
                settings.ApiKey = apiKey;
                settings.BaseUrl = "https://maxio.invalid/";
                settings.ProductFamilyHandle = "test-family";
            });
            services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => _maxio);
        }));

    private HttpClient Client(string? token = null)
    {
        var client = _application.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", token ?? ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string planHandle) =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle });

    private static async Task<JsonElement> ReadJson(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    [TestMethod]
    public async Task RequiresAToken()
    {
        var client = _application.CreateClient();

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe(client, "pro")).StatusCode);
        Assert.AreEqual(0, _maxio.CustomerCount);
    }

    [TestMethod]
    public async Task ListsPlansCheapestFirst()
    {
        var json = await ReadJson(await Client().GetAsync("api/subscription-plans"));

        var plans = json.GetProperty("subscriptionPlans").EnumerateArray().ToList();
        CollectionAssert.AreEqual(new[] { "basic", "pro" }, plans.Select(p => p.GetProperty("handle").GetString()).ToArray());
        Assert.AreEqual(29m, plans[0].GetProperty("price").GetDecimal());
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsItInTheAccount()
    {
        var client = Client();

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Subscribe(client, "pro")));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(4, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, _maxio.CustomerCount);
        Assert.AreEqual(1, _maxio.SubscriptionCount);

        var json = await ReadJson(await client.GetAsync("api/my-subscriptions"));
        var subscription = json.GetProperty("subscriptions").EnumerateArray().Single();
        Assert.AreEqual("pro", subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual(299m, subscription.GetProperty("price").GetDecimal());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(JsonValueKind.String, subscription.GetProperty("nextBillingDate").ValueKind);
    }

    [TestMethod]
    public async Task KeepsUsersApart()
    {
        await Subscribe(Client(), "pro");

        var json = await ReadJson(await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/my-subscriptions"));

        Assert.AreEqual(0, json.GetProperty("subscriptions").GetArrayLength());
    }

    [TestMethod]
    public async Task RejectsBadRequests()
    {
        var client = Client();

        Assert.AreEqual(HttpStatusCode.BadRequest, (await Subscribe(client, "")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsync("api/subscriptions", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Subscribe(client, "nope")).StatusCode);
        Assert.AreEqual(0, _maxio.CustomerCount);
    }

    [TestMethod]
    public async Task ReportsMaxioOutageAsBadGateway()
    {
        _maxio.Down = true;

        Assert.AreEqual(HttpStatusCode.BadGateway, (await Subscribe(Client(), "pro")).StatusCode);
    }

    [TestMethod]
    public async Task ReportsMissingConfigurationWithoutBreakingTheApi()
    {
        _application.Dispose();
        _application = CreateApplication(apiKey: "");
        var client = Client();

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync("api/catalog-brands")).StatusCode);
    }
}
