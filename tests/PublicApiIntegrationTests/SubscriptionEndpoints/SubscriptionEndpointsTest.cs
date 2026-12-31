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
using System.Text.Json;
using System.Threading.Tasks;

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
                // PostConfigure wins over user secrets, so these tests never reach a real site.
                services.PostConfigure<MaxioSettings>(settings =>
                {
                    settings.ApiKey = "test-key";
                    settings.BaseUrl = "https://maxio.invalid";
                    settings.ProductFamilyHandle = "plans";
                });
                services.AddHttpClient(nameof(IBillingGateway)).ConfigurePrimaryHttpMessageHandler(() => _maxio);
            }));
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RejectsAnonymousCallers(string method, string url)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (method == "POST") request.Content = Body("""{"planHandle":"eshop-pro"}""");

        var response = await _application.CreateClient().SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsPlansCheapestFirst()
    {
        var json = await ReadAsync(await Client().GetAsync("api/subscription-plans"));

        var handles = json.GetProperty("subscriptionPlans").EnumerateArray()
            .Select(p => p.GetProperty("handle").GetString()).ToArray();
        CollectionAssert.AreEqual(new[] { "basic-plan", "eshop-pro" }, handles);
    }

    [TestMethod]
    public async Task SubscribesTheTokenUserOnceAndShowsItInTheirAccount()
    {
        var client = Client();

        var first = await client.PostAsync("api/subscriptions", Body("""{"planHandle":"eshop-pro"}"""));
        var second = await client.PostAsync("api/subscriptions", Body("""{"planHandle":"eshop-pro"}"""));
        var mine = await ReadAsync(await client.GetAsync("api/my-subscriptions"));

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.AreEqual("demouser@microsoft.com", _maxio.Customers.Keys.Single());
        var subscription = mine.GetProperty("subscriptions").EnumerateArray().Single();
        Assert.AreEqual("eshop-pro", subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual(299m, subscription.GetProperty("price").GetDecimal());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(2030, subscription.GetProperty("nextBillingDate").GetDateTimeOffset().Year);
    }

    [TestMethod]
    public async Task DoesNotShowOneShoppersSubscriptionsToAnother()
    {
        await Client().PostAsync("api/subscriptions", Body("""{"planHandle":"eshop-pro"}"""));

        var other = await ReadAsync(await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/my-subscriptions"));

        Assert.AreEqual(0, other.GetProperty("subscriptions").GetArrayLength());
    }

    [TestMethod]
    [DataRow("{}", HttpStatusCode.BadRequest)]
    [DataRow("not json", HttpStatusCode.BadRequest)]
    [DataRow("""{"planHandle":"nope"}""", HttpStatusCode.NotFound)]
    public async Task RejectsBadSubscribeRequests(string body, HttpStatusCode expected)
    {
        var response = await Client().PostAsync("api/subscriptions", Body(body));

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _maxio.Subscriptions.Count);
    }

    private HttpClient Client(string? token = null)
    {
        var client = _application.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", token ?? ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }
}
