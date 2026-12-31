using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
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
    private readonly FakeMaxio _maxio = new();
    private WebApplicationFactory<Program> _application = null!;

    [TestInitialize]
    public void Initialize()
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                // Overrides whatever user-secrets hold, so these tests never reach a real site.
                services.PostConfigure<MaxioOptions>(options =>
                {
                    options.ApiKey = "test-key";
                    options.ProductFamilyHandle = "test-family";
                    options.BaseUrl = "https://maxio.invalid";
                });
                services.AddHttpClient<IBillingGateway, MaxioBillingGateway>()
                    .ConfigurePrimaryHttpMessageHandler(() => _maxio);
            }));
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresABearerToken(string method, string url)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (method == "POST") request.Content = PlanRequest("test-pro");

        var response = await _application.CreateClient().SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsItInTheAccount()
    {
        var client = ShopperClient();

        var plans = await ReadAsync(await client.GetAsync("api/subscription-plans"));
        Assert.AreEqual("test-pro", (string?)plans["subscriptionPlans"]![0]!["handle"]);

        var before = await ReadAsync(await client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(0, before["subscriptions"]!.AsArray().Count);

        var responses = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(_ => client.PostAsync("api/subscriptions", PlanRequest("test-pro"))));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(4, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, _maxio.CustomerCount);
        Assert.AreEqual(1, _maxio.SubscriptionCount);

        var after = await ReadAsync(await client.GetAsync("api/my-subscriptions"));
        var subscription = after["subscriptions"]!.AsArray().Single()!;
        Assert.AreEqual("test-pro", (string?)subscription["planHandle"]);
        Assert.AreEqual("active", (string?)subscription["state"]);
        Assert.AreEqual(299m, (decimal)subscription["price"]!);
        Assert.IsNotNull(subscription["nextBillingDate"]);
    }

    [TestMethod]
    [DataRow("", HttpStatusCode.BadRequest)]
    [DataRow("no-such-plan", HttpStatusCode.NotFound)]
    public async Task RejectsBadPlanHandles(string planHandle, HttpStatusCode expected)
    {
        var response = await ShopperClient().PostAsync("api/subscriptions", PlanRequest(planHandle));

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _maxio.SubscriptionCount);
    }

    private HttpClient ShopperClient()
    {
        var client = _application.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static StringContent PlanRequest(string planHandle) =>
        new($$"""{"planHandle":"{{planHandle}}"}""", Encoding.UTF8, "application/json");

    private static async Task<JsonNode> ReadAsync(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
    }
}
