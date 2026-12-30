using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.PublicApi.Billing.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static PublicApiIntegrationTests.SubscriptionEndpoints.MaxioStub;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>The PublicApi host with Maxio replaced at the HttpClient seam.</summary>
public sealed class MaxioStubbedApiFactory : WebApplicationFactory<Program>
{
    public MaxioStub Stub { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureTestServices(services =>
            services.AddHttpClient(MaxioBillingServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => Stub));
    }
}

[TestClass]
public class SubscriptionEndpointsTest
{
    // appsettings.test.json sets Maxio:ProductFamilyHandle = test-family.
    private const string Plans = "GET /product_families/handle%3Atest-family/products.json";

    private static HttpClient AuthorizedClient(MaxioStubbedApiFactory factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    [TestMethod]
    public async Task Plans_RequireAToken()
    {
        using var factory = new MaxioStubbedApiFactory();

        var response = await factory.CreateClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task Plans_ListTheFamilysProducts()
    {
        using var factory = new MaxioStubbedApiFactory();
        factory.Stub.On(Plans, HttpStatusCode.OK, Products(Product("eshop-pro", 29900), Product("basic-plan", 2900)));

        var response = await AuthorizedClient(factory).GetAsync("api/subscription-plans");
        var json = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        StringAssert.Contains(json, "\"handle\":\"eshop-pro\"");
        StringAssert.Contains(json, "\"truncated\":false");
    }

    [TestMethod]
    public async Task Subscribe_ToAnUnknownPlan_Is400()
    {
        using var factory = new MaxioStubbedApiFactory();
        factory.Stub.On(Plans, HttpStatusCode.OK, Products(Product("eshop-pro", 29900)));

        var response = await AuthorizedClient(factory).PostAsync("api/subscriptions",
            new StringContent("{\"planHandle\":\"nope\"}", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, factory.Stub.Count("POST /subscriptions.json"));
    }

    [TestMethod]
    public async Task Subscribe_CreatesASubscriptionForTheTokensUser()
    {
        using var factory = new MaxioStubbedApiFactory();
        factory.Stub
            .On(Plans, HttpStatusCode.OK, Products(Product("eshop-pro", 29900)))
            .On("GET /customers/lookup.json", HttpStatusCode.OK, Customer(42, "eshop:demouser@microsoft.com"))
            .On("GET /customers/42/subscriptions.json", HttpStatusCode.OK, "[]")
            .On("GET /site.json", HttpStatusCode.OK, Site(false))
            .On("POST /subscriptions.json", HttpStatusCode.Created, Subscription(7, "eshop-pro", "active"));

        var response = await AuthorizedClient(factory).PostAsync("api/subscriptions",
            new StringContent("{\"planHandle\":\"eshop-pro\"}", Encoding.UTF8, "application/json"));
        var json = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        StringAssert.Contains(json, "\"planHandle\":\"eshop-pro\"");
        StringAssert.Contains(json, "\"state\":\"active\"");
        StringAssert.Contains(factory.Stub.Calls.Find(c => c.Key == "GET /customers/lookup.json").Query, "eshop%3Ademouser%40microsoft.com");
    }

    [TestMethod]
    public async Task MySubscriptions_ForAShopperWhoNeverSubscribed_IsEmpty()
    {
        using var factory = new MaxioStubbedApiFactory();
        factory.Stub.On("GET /customers/lookup.json", HttpStatusCode.NotFound, "{}");

        var response = await AuthorizedClient(factory).GetAsync("api/my-subscriptions");
        var json = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        StringAssert.Contains(json, "\"subscriptions\":[]");
    }

    [TestMethod]
    public async Task Cancel_WhenMaxioIsUnreachable_Is502WithoutLeakingDetails()
    {
        using var factory = new MaxioStubbedApiFactory();
        factory.Stub.On("GET /customers/lookup.json", _ => throw new HttpRequestException("connection refused"));

        var response = await AuthorizedClient(factory).PostAsync("api/subscriptions/7/cancel", null);
        var json = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.IsFalse(json.Contains("maxio.test.invalid"));
    }
}
