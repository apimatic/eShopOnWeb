using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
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
    private readonly StubMaxio _maxio = new();
    private WebApplicationFactory<Program> _application = null!;
    private string? _apiKey = "test-key";

    [TestInitialize]
    public void Initialize()
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            // Applied after configuration binding, so a developer's own user-secrets are never used.
            services.PostConfigure<MaxioOptions>(options =>
            {
                options.ApiKey = _apiKey;
                options.ProductFamilyHandle = "test-family";
                options.BaseUrl = "https://maxio.test";
                options.PaymentCollectionMethod = null;
            });
            services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => _maxio);
        }));
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("GET", "api/my-subscriptions")]
    public async Task RequiresAToken(string method, string url)
    {
        var response = await Client(token: null).SendAsync(new HttpRequestMessage(new HttpMethod(method), url)
        {
            Content = method == "POST" ? Body("""{"planHandle":"gold"}""") : null
        });

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsPlans()
    {
        var plans = (await Client().GetFromJsonAsync<JsonElement>("api/subscription-plans")).GetProperty("subscriptionPlans");

        Assert.AreEqual("gold", plans[0].GetProperty("handle").GetString());
        Assert.AreEqual(15m, plans[0].GetProperty("price").GetDecimal());
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsItOnTheAccount()
    {
        var client = Client();

        var first = await client.PostAsync("api/subscriptions", Body("""{"planHandle":"gold"}"""));
        var second = await client.PostAsync("api/subscriptions", Body("""{"planHandle":"gold"}"""));

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var created = await first.Content.ReadFromJsonAsync<JsonElement>();
        var repeated = await second.Content.ReadFromJsonAsync<JsonElement>();
        Assert.IsFalse(created.GetProperty("alreadySubscribed").GetBoolean());
        Assert.IsTrue(repeated.GetProperty("alreadySubscribed").GetBoolean());

        var mine = (await client.GetFromJsonAsync<JsonElement>("api/my-subscriptions")).GetProperty("subscriptions");
        Assert.AreEqual(1, mine.GetArrayLength());
        Assert.AreEqual("gold", mine[0].GetProperty("planHandle").GetString());
        Assert.AreEqual(15m, mine[0].GetProperty("price").GetDecimal());
        Assert.AreEqual("active", mine[0].GetProperty("state").GetString());
        Assert.AreEqual(DateTimeOffset.Parse("2030-02-01T00:00:00Z"), mine[0].GetProperty("nextBillingAt").GetDateTimeOffset());
    }

    [TestMethod]
    public async Task TakesTheShopperFromTheTokenOnly()
    {
        await Client().PostAsync("api/subscriptions",
            Body("""{"planHandle":"gold","shopper":{"userName":"admin@microsoft.com","email":"admin@microsoft.com"}}"""));

        var admin = await Client(ApiTokenHelper.GetAdminUserToken()).GetFromJsonAsync<JsonElement>("api/my-subscriptions");

        Assert.AreEqual(0, admin.GetProperty("subscriptions").GetArrayLength());
    }

    [TestMethod]
    [DataRow("{}", HttpStatusCode.BadRequest)]
    [DataRow("""{"planHandle":"  "}""", HttpStatusCode.BadRequest)]
    [DataRow("""{"planHandle":"missing"}""", HttpStatusCode.NotFound)]
    public async Task RejectsBadRequests(string body, HttpStatusCode expected)
    {
        var response = await Client().PostAsync("api/subscriptions", Body(body));

        Assert.AreEqual(expected, response.StatusCode);
    }

    [TestMethod]
    public async Task ReportsASignupRefusedByMaxio()
    {
        _maxio.RejectSignupsWith = "No payment method was on file";

        var response = await Client().PostAsync("api/subscriptions", Body("""{"planHandle":"gold"}"""));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "No payment method was on file");
    }

    [TestMethod]
    public async Task IsUnavailableWhenNotConfigured()
    {
        _apiKey = null;

        var response = await Client().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    private HttpClient Client() => Client(ApiTokenHelper.GetNormalUserToken());

    private HttpClient Client(string? token)
    {
        // Start on https so that no redirect (which would drop the token) is involved.
        var client = _application.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return client;
    }

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");
}
