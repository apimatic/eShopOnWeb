using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxio _maxio = new();
    private WebApplicationFactory<Program> _application = null!;

    [TestInitialize]
    public void Initialize() => _application = CreateApplication(apiKey: "test-key");

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    [TestMethod]
    public async Task RequiresAToken()
    {
        var client = _application.CreateClient();

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions", Json("""{"planHandle":"test-pro"}"""))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
    }

    [TestMethod]
    public async Task ListsPlansFromTheConfiguredFamily()
    {
        var plans = (await ReadAsync(await SignedInClient().GetAsync("api/subscription-plans")))["plans"]!.AsArray();

        CollectionAssert.AreEqual(new[] { "test-basic", "test-pro" }, plans.Select(p => (string)p!["handle"]!).ToArray());
        Assert.AreEqual(299m, (decimal)plans[1]!["price"]!);
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsItInTheAccount()
    {
        var client = SignedInClient();

        var responses = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(_ => client.PostAsync("api/subscriptions", Json("""{"planHandle":"test-pro"}"""))));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(4, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, _maxio.CustomerCount);
        Assert.AreEqual(1, _maxio.SubscriptionCount);

        var mine = (await ReadAsync(await client.GetAsync("api/my-subscriptions")))["subscriptions"]!.AsArray();
        Assert.AreEqual(1, mine.Count);
        Assert.AreEqual("test-pro", (string)mine[0]!["planHandle"]!);
        Assert.AreEqual("active", (string)mine[0]!["state"]!);
        Assert.AreEqual(29900, (int)mine[0]!["priceInCents"]!);
        Assert.IsNotNull(mine[0]!["nextBillingDate"]);
    }

    [DataTestMethod]
    [DataRow("""{"planHandle":"nope"}""", HttpStatusCode.NotFound)]
    [DataRow("""{}""", HttpStatusCode.BadRequest)]
    [DataRow("not json", HttpStatusCode.BadRequest)]
    public async Task RejectsBadRequests(string body, HttpStatusCode expected)
    {
        var response = await SignedInClient().PostAsync("api/subscriptions", Json(body));

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _maxio.CustomerCount);
    }

    [TestMethod]
    public async Task ReportsUnavailableWhenBillingIsNotConfigured()
    {
        _application.Dispose();
        _application = CreateApplication(apiKey: "");

        var response = await SignedInClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("Maxio:"), "Setting names belong in the log.");
    }

    private WebApplicationFactory<Program> CreateApplication(string apiKey) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            // Overrides whatever user-secrets or the environment hold, so no test reaches a real site.
            services.PostConfigure<MaxioOptions>(options =>
            {
                options.ApiKey = apiKey;
                options.Subdomain = "test";
                options.ProductFamilyHandle = "test-family";
                options.BaseUrl = "http://maxio.test";
            });
            services.AddHttpClient<IBillingGateway, MaxioBillingGateway>().ConfigurePrimaryHttpMessageHandler(() => _maxio);
        }));

    private HttpClient SignedInClient()
    {
        var client = _application.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static async Task<JsonNode> ReadAsync(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
    }
}
