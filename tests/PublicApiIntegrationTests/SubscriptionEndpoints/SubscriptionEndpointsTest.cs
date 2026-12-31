using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeBillingGateway _billing = new();
    private WebApplicationFactory<Program> _application = null!;

    [TestInitialize]
    public void Initialize() =>
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IBillingGateway>(_billing)));

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    private HttpClient NewClient(string? token)
    {
        // Start on https so that the redirect cannot drop the Authorization header.
        var client = _application.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Authorization = token is null ? null : new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private HttpClient Shopper() => NewClient(ApiTokenHelper.GetNormalUserToken());

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("GET", "api/my-subscriptions")]
    public async Task RequiresAToken(string method, string path)
    {
        var response = await NewClient(null).SendAsync(new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = method == "POST" ? Json("""{"planHandle":"pro"}""") : null
        });

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsPlansCheapestFirst()
    {
        var response = await Shopper().GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        CollectionAssert.AreEqual(new[] { "basic", "pro" }, response!.SubscriptionPlans.Select(p => p.Handle).ToArray());
        Assert.AreEqual(29m, response.SubscriptionPlans[0].Price);
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsItInTheAccount()
    {
        var client = Shopper();

        var first = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""));
        var second = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""));
        var mine = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var created = await first.Content.ReadFromJsonAsync<CreateSubscriptionResponse>();
        var repeated = await second.Content.ReadFromJsonAsync<CreateSubscriptionResponse>();
        Assert.IsFalse(created!.AlreadySubscribed);
        Assert.IsTrue(repeated!.AlreadySubscribed);
        var subscription = mine!.Subscriptions.Single();
        Assert.AreEqual(created.Subscription.Id, subscription.Id);
        Assert.AreEqual(("pro", 299m, "active"), (subscription.PlanHandle, subscription.Price, subscription.State));
        Assert.IsNotNull(subscription.NextBillingDate);
    }

    [TestMethod]
    public async Task TakesTheIdentityFromTheTokenAndNotTheBody()
    {
        await Shopper().PostAsync("api/subscriptions",
            Json("""{"planHandle":"pro","subscriber":{"userName":"admin@microsoft.com"}}"""));

        Assert.AreEqual("demouser@microsoft.com", _billing.Customers.Single().Reference);
    }

    [TestMethod]
    [DataRow("{}", HttpStatusCode.BadRequest)]
    [DataRow("""{"planHandle":""", HttpStatusCode.BadRequest)]
    [DataRow("""{"planHandle":"nope"}""", HttpStatusCode.NotFound)]
    public async Task RefusesABadRequest(string body, HttpStatusCode expected)
    {
        var response = await Shopper().PostAsync("api/subscriptions", Json(body));

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _billing.Subscriptions.Count);
    }

    [TestMethod]
    public async Task MapsBillingFailuresToStatusCodes()
    {
        _billing.BeforeCreateSubscription = () => throw new BillingRejectedException(new[] { "Card required." });
        var rejected = await Shopper().PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""));

        _billing.BeforeCreateSubscription = () => throw new BillingUnavailableException("down");
        var unavailable = await Shopper().PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""));

        _billing.BeforeCreateSubscription = () => throw new BillingConfigurationException("Maxio:ApiKey is not set.");
        var misconfigured = await Shopper().PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadGateway, unavailable.StatusCode);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, misconfigured.StatusCode);
        Assert.IsFalse((await misconfigured.Content.ReadAsStringAsync()).Contains("ApiKey"));
    }
}
