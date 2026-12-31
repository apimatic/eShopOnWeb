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
    private readonly FakeMaxio _maxio = new();
    private WebApplicationFactory<Program> _application = null!;

    [TestInitialize]
    public void Initialize()
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                // Overrides whatever the machine has configured, so tests never reach a real site.
                services.PostConfigure<MaxioSettings>(settings =>
                {
                    settings.ApiKey = "test-key";
                    settings.ProductFamilyHandle = "test-family";
                    settings.BaseUrl = "https://maxio.test";
                });
                services.AddHttpClient<IBillingGateway, MaxioBillingGateway>()
                    .ConfigurePrimaryHttpMessageHandler(() => _maxio);
            }));
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    private HttpClient NewClient(string? token)
    {
        // Starting on https avoids a redirect, which would drop the Authorization header.
        var client = _application.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    [TestMethod]
    [DataRow("api/subscription-plans")]
    [DataRow("api/my-subscriptions")]
    public async Task RequiresATokenToRead(string url)
    {
        var response = await NewClient(token: null).GetAsync(url);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task RequiresATokenToSubscribe()
    {
        var response = await NewClient(token: null).PostAsync("api/subscriptions", Body("""{"planHandle":"test-pro"}"""));

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, _maxio.CustomerCount);
    }

    [TestMethod]
    public async Task ListsPlansCheapestFirst()
    {
        var response = await NewClient(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var plans = (await ReadAsync(response)).GetProperty("subscriptionPlans").EnumerateArray().ToList();
        CollectionAssert.AreEqual(new[] { "test-basic", "test-pro" },
            plans.Select(p => p.GetProperty("handle").GetString()).ToArray());
        Assert.AreEqual(29m, plans[0].GetProperty("price").GetDecimal());
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsItInTheAccount()
    {
        var client = NewClient(ApiTokenHelper.GetNormalUserToken());

        var first = await client.PostAsync("api/subscriptions", Body("""{"planHandle":"test-pro"}"""));
        var second = await client.PostAsync("api/subscriptions", Body("""{"planHandle":"test-pro"}"""));
        var mine = await ReadAsync(await client.GetAsync("api/my-subscriptions"));

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.IsTrue((await ReadAsync(second)).GetProperty("alreadySubscribed").GetBoolean());

        var subscription = mine.GetProperty("subscriptions").EnumerateArray().Single();
        Assert.AreEqual("test-pro", subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(299m, subscription.GetProperty("price").GetDecimal());
        Assert.AreEqual("2027-01-31T00:00:00+00:00", subscription.GetProperty("nextBillingDate").GetString());
    }

    [TestMethod]
    public async Task CreatesOneCustomerAndSubscriptionForADoubleClick()
    {
        var client = NewClient(ApiTokenHelper.GetNormalUserToken());

        var responses = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(_ => client.PostAsync("api/subscriptions", Body("""{"planHandle":"test-pro"}"""))));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(4, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, _maxio.CustomerCount);
        Assert.AreEqual(1, _maxio.SubscriptionCount);
    }

    [TestMethod]
    [DataRow("""{}""", HttpStatusCode.BadRequest)]
    [DataRow("""{"planHandle":" "}""", HttpStatusCode.BadRequest)]
    [DataRow("""not json""", HttpStatusCode.BadRequest)]
    [DataRow("""{"planHandle":"no-such-plan"}""", HttpStatusCode.NotFound)]
    public async Task RejectsBadRequests(string body, HttpStatusCode expected)
    {
        var response = await NewClient(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions", Body(body));

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _maxio.CustomerCount);
    }
}
