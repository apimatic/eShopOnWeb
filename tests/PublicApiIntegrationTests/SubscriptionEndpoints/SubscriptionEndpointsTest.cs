using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.UnitTests.Builders;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Exercises the real pipeline (authentication, routing, errors) over an in-memory billing system, so
/// that tests never touch a Maxio site.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeBillingGateway _billing = new();
    private WebApplicationFactory<Program> _application = null!;

    [TestInitialize]
    public void Initialize()
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IBillingGateway>();
                services.AddSingleton<IBillingGateway>(_billing);
            }));
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    private HttpClient Client(string? token = null)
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

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>();

    [TestMethod]
    public async Task RequiresAToken()
    {
        var client = Client();

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await client.PostAsync("api/subscriptions", Body("""{"planHandle":"pro"}"""))).StatusCode);
    }

    [TestMethod]
    public async Task ListsPlansWithPrices()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var plans = (await ReadAsync(response)).GetProperty("subscriptionPlans");
        var pro = plans.EnumerateArray().Single(p => p.GetProperty("handle").GetString() == "pro");
        Assert.AreEqual(299m, pro.GetProperty("price").GetDecimal());
        Assert.AreEqual("USD", pro.GetProperty("currency").GetString());
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsItInTheAccount()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());

        var created = await client.PostAsync("api/subscriptions", Body("""{"planHandle":"pro"}"""));
        var repeated = await client.PostAsync("api/subscriptions", Body("""{"planHandle":"pro"}"""));

        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, repeated.StatusCode);
        Assert.IsTrue((await ReadAsync(repeated)).GetProperty("alreadySubscribed").GetBoolean());

        var subscription = (await ReadAsync(created)).GetProperty("subscription");
        Assert.AreEqual("pro", subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(299m, subscription.GetProperty("price").GetDecimal());
        Assert.AreNotEqual(JsonValueKind.Null, subscription.GetProperty("nextBillingDate").ValueKind);

        var mine = await ReadAsync(await client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(1, mine.GetProperty("subscriptions").GetArrayLength());
    }

    [TestMethod]
    public async Task TakesTheShopperFromTheTokenOnly()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        await shopper.PostAsync("api/subscriptions",
            Body("""{"planHandle":"pro","customerReference":"eshoponweb:admin@microsoft.com"}"""));

        var admin = await ReadAsync(await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/my-subscriptions"));

        Assert.AreEqual("eshoponweb:demouser@microsoft.com", _billing.Customers.Single().Customer.Reference);
        Assert.AreEqual(0, admin.GetProperty("subscriptions").GetArrayLength());
    }

    [DataTestMethod]
    [DataRow("""{}""", HttpStatusCode.BadRequest)]
    [DataRow("""{not json""", HttpStatusCode.BadRequest)]
    [DataRow("""{"planHandle":"nope"}""", HttpStatusCode.NotFound)]
    [DataRow("""{"planHandle":"card-only"}""", HttpStatusCode.UnprocessableEntity)]
    public async Task RejectsBadRequests(string body, HttpStatusCode expected)
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions", Body(body));

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _billing.Customers.Count);
    }
}
