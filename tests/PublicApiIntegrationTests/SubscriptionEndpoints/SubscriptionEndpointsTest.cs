using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.DependencyInjection;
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
                // Overrides any real settings in user-secrets, so tests never reach a real site.
                services.PostConfigure<MaxioOptions>(options =>
                {
                    options.ApiKey = "test-key";
                    options.Subdomain = "unused";
                    options.BaseUrl = "https://maxio.test";
                    options.ProductFamilyHandle = "test-family";
                });
                services.AddHttpClient<IBillingGateway, MaxioBillingGateway>()
                    .ConfigurePrimaryHttpMessageHandler(() => _maxio);
            }));
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    private HttpClient NewClient(string? token)
    {
        // Calling https directly avoids a redirect, which would silently drop the Authorization header.
        var client = _application.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (token != null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return client;
    }

    private static StringContent Subscribe(string planHandle) =>
        new(JsonSerializer.Serialize(new { planHandle }), Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task ReturnsNotAuthorizedWithoutAToken()
    {
        var client = NewClient(null);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions", Subscribe("pro"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsUnarchivedPlans()
    {
        var response = await NewClient(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var plan = body.GetProperty("subscriptionPlans").EnumerateArray().Single();
        Assert.AreEqual("pro", plan.GetProperty("handle").GetString());
        Assert.AreEqual(299m, plan.GetProperty("price").GetDecimal());
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsItInTheAccount()
    {
        var client = NewClient(ApiTokenHelper.GetNormalUserToken());

        var first = await client.PostAsync("api/subscriptions", Subscribe("pro"));
        var second = await client.PostAsync("api/subscriptions", Subscribe("pro"));
        var mine = await client.GetFromJsonAsync<JsonElement>("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var subscription = mine.GetProperty("subscriptions").EnumerateArray().Single();
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(299m, subscription.GetProperty("price").GetDecimal());
        Assert.AreEqual(2030, subscription.GetProperty("nextBillingDate").GetDateTimeOffset().Year);

        Assert.AreEqual(1, _maxio.Requests.Count(r => r.StartsWith("POST https://maxio.test/customers.json")));
        Assert.AreEqual(1, _maxio.Requests.Count(r => r.StartsWith("POST https://maxio.test/subscriptions.json")));
        Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:x")), _maxio.Authorization);
        var sent = _maxio.LastSubscriptionBody!["subscription"]!;
        Assert.AreEqual("pro", sent["product_handle"]!.ToString());
        Assert.AreEqual("remittance", sent["payment_collection_method"]!.ToString());
        Assert.AreEqual("demouser@microsoft.com:pro:1", sent["reference"]!.ToString());
    }

    [TestMethod]
    public async Task ReturnsNotFoundForAnUnknownPlan()
    {
        var response = await NewClient(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions", Subscribe("old"));

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task ReturnsServiceUnavailableWhenBillingIsDown()
    {
        _maxio.FailWith = HttpStatusCode.InternalServerError;

        var response = await NewClient(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }
}
