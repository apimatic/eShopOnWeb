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
    private readonly BillingHandler _billing = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Setup()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<MaxioOptions>(settings =>
                {
                    settings.ApiKey = "test-only";
                    settings.ProductFamilyHandle = "sample";
                    settings.Subdomain = null;
                    settings.BaseUrl = "https://billing.invalid/prefix";
                });
                services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => _billing);
            }));
        _client = _app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client.Dispose();
        _app.Dispose();
    }

    private async Task SignInAsync(string username = "demouser@microsoft.com")
    {
        var response = await _client.PostAsJsonAsync("/api/authenticate",
            new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var result = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(result!.Result);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", result.Token);
    }

    private Task<HttpResponseMessage> SubscribeAsync(string handle = "annual") =>
        _client.PostAsJsonAsync("/api/subscriptions", new { productHandle = handle });

    [TestMethod]
    public async Task RequiresBearerEvenWithSignInCookie()
    {
        await SignInAsync();
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(0, _billing.Requests);
    }

    [TestMethod]
    public async Task ListsOnlyEligibleFamilyPlansAndValidatesBeforeWriting()
    {
        await SignInAsync();
        var catalog = await _client.GetFromJsonAsync<SubscriptionPlansResponse>("/api/subscription-plans");
        var plan = catalog!.Plans.Single();
        Assert.AreEqual("annual", plan.ProductHandle);
        Assert.AreEqual(4575L, plan.PriceInCents);
        Assert.AreEqual("EUR", plan.Currency);
        Assert.AreEqual(12, plan.Interval);

        Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(" ")).StatusCode);
        var spoof = await _client.PostAsJsonAsync("/api/subscriptions",
            new { productHandle = "annual", customerId = 42 });
        Assert.AreEqual(HttpStatusCode.BadRequest, spoof.StatusCode);
        foreach (var unavailable in new[] { "unknown", "archived", "other", "card" })
            Assert.AreEqual(HttpStatusCode.NotFound, (await SubscribeAsync(unavailable)).StatusCode);
        Assert.AreEqual(0, _billing.CustomerPosts);
        Assert.AreEqual(0, _billing.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ConcurrentSignupsCreateOnceAndReadLiveDataOnlyForTheOwner()
    {
        await SignInAsync();
        var empty = await _client.GetFromJsonAsync<MySubscriptionsResponse>("/api/my-subscriptions");
        Assert.AreEqual(0, empty!.Subscriptions.Count);
        Assert.AreEqual(0, _billing.CustomerPosts);

        var responses = await Task.WhenAll(SubscribeAsync(), SubscribeAsync(), SubscribeAsync());
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(2, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        foreach (var response in responses)
        {
            var signup = await response.Content.ReadFromJsonAsync<SubscribeResponse>();
            Assert.AreEqual(91L, signup!.Subscription.Id);
            Assert.AreEqual(4100L, signup.Subscription.Plan.PriceInCents);
            Assert.AreEqual(DateTimeOffset.Parse("2030-05-02T12:00:00-05:00"), signup.Subscription.NextBillingAt);
        }

        _billing.State = "past_due";
        var account = await _client.GetFromJsonAsync<MySubscriptionsResponse>("/api/my-subscriptions");
        Assert.AreEqual("past_due", account!.Subscriptions.Single().State);
        Assert.AreEqual(1, _billing.CustomerPosts);
        Assert.AreEqual(1, _billing.SubscriptionPosts);

        await SignInAsync("admin@microsoft.com");
        var other = await _client.GetFromJsonAsync<MySubscriptionsResponse>("/api/my-subscriptions");
        Assert.AreEqual(0, other!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ReconcilesACommittedWriteAfterTheConnectionDrops()
    {
        await SignInAsync();
        _billing.LoseWriteResponses = true;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(91L, (await response.Content.ReadFromJsonAsync<SubscribeResponse>())!.Subscription.Id);
        Assert.AreEqual(1, _billing.CustomerPosts);
        Assert.AreEqual(1, _billing.SubscriptionPosts);
    }

    [TestMethod]
    public async Task RejectedEnrollmentCanRetryWithTheSameCustomer()
    {
        await SignInAsync();
        _billing.RejectSubscription = true;
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await SubscribeAsync()).StatusCode);
        _billing.RejectSubscription = false;
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.CustomerPosts);
        Assert.AreEqual(2, _billing.SubscriptionPosts);
    }

    [TestMethod]
    public async Task MismatchedSubscriptionOwnerFailsClosed()
    {
        await SignInAsync();
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync()).StatusCode);
        _billing.WrongOwner = true;
        var response = await _client.GetAsync("/api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("someone-else"));
        Assert.AreEqual(HttpStatusCode.BadGateway, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.SubscriptionPosts);
    }

    [TestMethod]
    public async Task FailedLookupIsNotAbsenceAndProviderDetailsStayPrivate()
    {
        await SignInAsync();
        _billing.LookupFailure = true;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private failure"));
        Assert.AreEqual(0, _billing.CustomerPosts);
        Assert.AreEqual(0, _billing.SubscriptionPosts);
    }
}
