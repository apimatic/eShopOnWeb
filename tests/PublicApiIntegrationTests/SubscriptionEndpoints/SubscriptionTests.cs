using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private const string Shopper = "demouser@microsoft.com";
    private readonly MaxioHandler _maxio = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Maxio:BaseUrl", "https://billing.invalid/proxy")
                .UseSetting("Maxio:ApiKey", "test-only")
                .UseSetting("Maxio:ProductFamilyHandle", "sample-family")
                .ConfigureServices(services =>
                {
                    services.AddHttpClient(nameof(ISubscriptionBilling))
                        .ConfigurePrimaryHttpMessageHandler(() => _maxio);
                });
        });
        _client = ProgramTest.CreateHttpsClient(_app);
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client.Dispose();
        _app.Dispose();
    }

    private async Task AuthenticateAsync(string username = Shopper)
    {
        var response = await _client.PostAsJsonAsync("api/authenticate",
            new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var login = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(login!.Result);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.Token);
    }

    [TestMethod]
    public async Task RequiresBearerEvenWithIdentityCookie()
    {
        await AuthenticateAsync();
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await PostAsync()).StatusCode);
        Assert.AreEqual(0, _maxio.Requests);
    }

    [TestMethod]
    public async Task ListsOnlyEligibleFamilyProductsAndRejectsInvalidSelectionsBeforeCreatingCustomer()
    {
        await AuthenticateAsync();
        _maxio.FullFirstPage = true;
        var response = await _client.GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");
        Assert.AreEqual(3, _maxio.Requests);
        _maxio.FullFirstPage = false;
        var plan = response!.Plans.Single();
        Assert.AreEqual(new SubscriptionPlan("starter", "Starter", 4200, "EUR", 2, "month"), plan);
        foreach (var handle in new[] { "", "archived", "other-family", "needs-card", "missing" })
        {
            Assert.AreEqual(HttpStatusCode.BadRequest, (await PostAsync(handle)).StatusCode);
        }
        Assert.AreEqual(0, _maxio.CustomerPosts);
    }

    [TestMethod]
    public async Task DoubleClickCreatesOnceAndReadsLivePriceAndStateOnlyForTokenOwner()
    {
        await AuthenticateAsync();
        Assert.AreEqual(0, (await MineAsync()).Subscriptions.Count);
        var responses = await Task.WhenAll(PostAsync(), PostAsync());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK },
            responses.Select(r => r.StatusCode).ToArray());
        foreach (var response in responses)
        {
            var enrollment = await response.Content.ReadFromJsonAsync<Enrollment>();
            Assert.AreEqual(response.StatusCode == HttpStatusCode.Created, enrollment!.Created);
            Assert.AreEqual(85L, enrollment.Subscription.Id);
            Assert.AreEqual("active", enrollment.Subscription.State);
            Assert.AreEqual(3700L, enrollment.Subscription.Plan.PriceInCents);
            Assert.AreEqual(DateTimeOffset.Parse("2030-01-15T00:00:00Z"), enrollment.Subscription.NextBillingDate);
        }
        _maxio.State = "on_hold";
        var subscription = (await MineAsync()).Subscriptions.Single();
        Assert.AreEqual("on_hold", subscription.State);
        Assert.IsNull(subscription.NextBillingDate);
        Assert.AreEqual(HttpStatusCode.OK, (await PostAsync()).StatusCode);
        Assert.AreEqual(1, _maxio.CustomerPosts);
        Assert.AreEqual(1, _maxio.SubscriptionPosts);
        Assert.AreEqual(Shopper, _maxio.CustomerEmail);
        await AuthenticateAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await MineAsync()).Subscriptions.Count);
    }

    [TestMethod]
    public async Task RejectsAProviderResponseForAnotherCustomer()
    {
        await AuthenticateAsync();
        Assert.AreEqual(HttpStatusCode.Created, (await PostAsync()).StatusCode);
        _maxio.WrongOwner = true;
        var response = await _client.GetAsync("api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("unrelated"));
    }

    [TestMethod]
    public async Task RecoversWhenCustomerCreationRacesAndSubscriptionResponseIsLost()
    {
        await AuthenticateAsync();
        _maxio.CustomerConflict = true;
        _maxio.LoseSubscriptionResponse = true;
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await PostAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await PostAsync()).StatusCode);
        Assert.AreEqual(1, _maxio.SubscriptionPosts);
        Assert.AreEqual(1, _maxio.CustomerPosts);
    }

    [TestMethod]
    public async Task DoesNotExposeProviderErrorsOrRetryRejectedSignup()
    {
        await AuthenticateAsync();
        _maxio.RejectSubscription = true;
        var response = await PostAsync();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private detail"));
        Assert.AreEqual(1, _maxio.SubscriptionPosts);
        Assert.AreEqual(0, (await MineAsync()).Subscriptions.Count);
    }

    [TestMethod]
    public void UsesSpecServerUnlessOverridden()
    {
        var options = new MaxioOptions { Subdomain = "example" };
        Assert.AreEqual("https://example.chargify.com/", options.GetBaseAddress()!.AbsoluteUri);
        options.BaseUrl = "http://localhost:1000/prefix";
        Assert.AreEqual(options.BaseUrl, options.GetBaseAddress()!.AbsoluteUri);
    }

    private Task<HttpResponseMessage> PostAsync(string handle = "starter") =>
        _client.PostAsJsonAsync("api/subscriptions", new { productHandle = handle, customerId = 999, email = "bogus@example.org" });

    private async Task<ListMySubscriptionsResponse> MineAsync() =>
        (await _client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions?customerId=41"))!;
}
