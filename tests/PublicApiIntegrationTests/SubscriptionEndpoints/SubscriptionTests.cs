using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private readonly BillingHandler _provider = new();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Start()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<MaxioOptions>(options =>
                {
                    options.ApiKey = "test-key";
                    options.Subdomain = null;
                    options.BaseUrl = "https://billing.invalid/v1";
                    options.ProductFamilyHandle = "sample";
                });
                services.AddHttpClient(nameof(MaxioClient)).ConfigurePrimaryHttpMessageHandler(() => _provider);
            }));
        _client = ProgramTest.CreateClient(_factory);
    }

    [TestCleanup]
    public void Stop()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private async Task SignInAsync(string username = "demouser@microsoft.com")
    {
        var result = await _client.PostAsJsonAsync("api/authenticate",
            new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var login = await result.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(login!.Result);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.Token);
    }

    private Task<HttpResponseMessage> SubscribeAsync(string planHandle = "monthly") =>
        _client.PostAsJsonAsync("api/subscriptions", new { planHandle });

    private async Task<ListSubscriptionsResponse> MineAsync() =>
        (await _client.GetFromJsonAsync<ListSubscriptionsResponse>("api/my-subscriptions"))!;

    [TestMethod]
    public async Task RequiresBearerOnEveryRouteEvenWithAnIdentityCookie()
    {
        await SignInAsync();
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, _provider.Requests);
    }

    [TestMethod]
    public async Task FiltersCatalogAndRejectsInvalidOrSpoofedEnrollmentBeforeWriting()
    {
        await SignInAsync();
        var list = await _client.GetFromJsonAsync<ListPlansResponse>("api/subscription-plans");
        Assert.AreEqual("monthly", list!.Plans.Single().Handle);
        Assert.AreEqual(1200L, list.Plans.Single().PriceInCents);
        foreach (var handle in new[] { " ", "unknown", "archived", "other-family", "card-only" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(handle)).StatusCode);

        var forged = await _client.PostAsJsonAsync("api/subscriptions", new { planHandle = "monthly", userId = "someone" });
        Assert.AreEqual(HttpStatusCode.BadRequest, forged.StatusCode);
        Assert.AreEqual(0, _provider.CustomersCreated);
        Assert.AreEqual(0, _provider.SubscriptionsCreated);
    }

    [TestMethod]
    public async Task DoubleClickCreatesOnceAndReadsLiveStateOnlyForTheOwner()
    {
        await SignInAsync();
        Assert.AreEqual(0, (await MineAsync()).Subscriptions.Count);
        var results = await Task.WhenAll(SubscribeAsync(), SubscribeAsync());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK },
            results.Select(result => result.StatusCode).ToArray());
        foreach (var result in results)
        {
            var response = await result.Content.ReadFromJsonAsync<SubscribeResponse>();
            Assert.AreEqual(71L, response!.Subscription.Id);
            Assert.AreEqual("active", response.Subscription.State);
            Assert.AreEqual("monthly", response.Subscription.Plan.Handle);
            Assert.AreEqual(1200L, response.Subscription.Plan.PriceInCents);
            Assert.AreEqual(DateTimeOffset.Parse("2030-10-11T10:00:00Z"), response.Subscription.NextBillingAt);
        }

        _provider.State = "past_due";
        _provider.CatalogPrice = 1800;
        var mine = (await MineAsync()).Subscriptions.Single();
        Assert.AreEqual("past_due", mine.State);
        Assert.AreEqual(1200L, mine.Plan.PriceInCents);
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _provider.CustomersCreated);
        Assert.AreEqual(1, _provider.SubscriptionsCreated);

        await SignInAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await MineAsync()).Subscriptions.Count);
    }

    [TestMethod]
    public async Task ReconcilesAmbiguousWritesWithoutPostingTwice()
    {
        await SignInAsync();
        _provider.LoseWriteResponses = true;
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(71L, (await MineAsync()).Subscriptions.Single().Id);
        Assert.AreEqual(1, _provider.CustomersCreated);
        Assert.AreEqual(1, _provider.SubscriptionsCreated);
    }

    [TestMethod]
    public async Task FailsClosedOnMismatchedCustomer()
    {
        await SignInAsync();
        await SubscribeAsync();
        _provider.WrongOwner = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
    }

    [TestMethod]
    public async Task DevelopmentRefusesLiveEnrollment()
    {
        await SignInAsync();
        _provider.TestSite = false;
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(0, _provider.CustomersCreated);
    }

    [TestMethod]
    public async Task RejectedEnrollmentDoesNotReportSuccessOrDuplicateTheCustomerOnRetry()
    {
        await SignInAsync();
        _provider.RejectEnrollment = true;
        var rejected = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.IsFalse((await rejected.Content.ReadAsStringAsync()).Contains("private provider details"));
        Assert.AreEqual(0, (await MineAsync()).Subscriptions.Count);

        _provider.RejectEnrollment = false;
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _provider.CustomersCreated);
    }

    [TestMethod]
    public async Task PausesAfterRateLimitAndDoesNotExposeProviderErrors()
    {
        await SignInAsync();
        _provider.RateLimited = true;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private provider details"));
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _provider.Requests);
    }
}
