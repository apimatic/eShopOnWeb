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
    private readonly MaxioHandler _maxio = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
            host.ConfigureServices(services =>
            {
                services.PostConfigure<MaxioOptions>(options =>
                {
                    options.BaseUrl = "https://billing.invalid/prefix";
                    options.Subdomain = "unused";
                    options.ProductFamilyHandle = "membership";
                    options.ApiKey = "fake-key";
                });
                services.AddHttpClient(nameof(ISubscriptionBilling)).ConfigurePrimaryHttpMessageHandler(() => _maxio);
            }));
        _client = _app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = false
        });
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client.Dispose();
        _app.Dispose();
    }

    private async Task LoginAsync(string username = "demouser@microsoft.com")
    {
        var result = await _client.PostAsJsonAsync("/api/authenticate",
            new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var auth = await result.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(auth!.Result);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
    }

    private Task<HttpResponseMessage> SubscribeAsync(string handle = "monthly") =>
        _client.PostAsJsonAsync("/api/subscriptions", new { productHandle = handle });

    private async Task<MySubscriptionsResponse> MineAsync() =>
        (await _client.GetFromJsonAsync<MySubscriptionsResponse>("/api/my-subscriptions"))!;

    [TestMethod]
    public async Task AllRoutesRequireBearerEvenWithIdentityCookie()
    {
        using var cookies = _app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
        await cookies.PostAsJsonAsync("/api/authenticate",
            new { username = "demouser@microsoft.com", password = AuthorizationConstants.DEFAULT_PASSWORD });
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await cookies.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await cookies.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await cookies.PostAsJsonAsync("/api/subscriptions",
            new { productHandle = "monthly" })).StatusCode);
        Assert.IsNull(_maxio.LastUri);
    }

    [TestMethod]
    public async Task CatalogUsesOverrideAndFiltersBeforeWriting()
    {
        await LoginAsync();
        var response = await _client.GetFromJsonAsync<SubscriptionPlansResponse>("/api/subscription-plans");
        Assert.AreEqual("billing.invalid", _maxio.LastUri!.Host);
        Assert.AreEqual(new SubscriptionPlan("monthly", "Membership", 1200, "CAD", 1, "month"), response!.Plans.Single());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(" ")).StatusCode);
        var spoof = await _client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "monthly", customerId = 42 });
        Assert.AreEqual(HttpStatusCode.BadRequest, spoof.StatusCode);
        foreach (var handle in new[] { "retired", "requires-card", "other", "unknown" })
            Assert.AreEqual(HttpStatusCode.NotFound, (await SubscribeAsync(handle)).StatusCode);
        Assert.AreEqual(0, _maxio.CustomerWrites);
        Assert.AreEqual(0, _maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConcurrentEnrollmentIsIsolatedAndReturnsActualSubscriptionPrice()
    {
        await LoginAsync();
        Assert.AreEqual(0, (await MineAsync()).Subscriptions.Count);
        Assert.AreEqual(0, _maxio.CustomerWrites);

        var results = await Task.WhenAll(Enumerable.Range(1, 6).Select(_ => SubscribeAsync()));
        Assert.AreEqual(1, results.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(5, results.Count(r => r.StatusCode == HttpStatusCode.OK));
        var current = (await MineAsync()).Subscriptions.Single();
        foreach (var result in results)
        {
            var body = await result.Content.ReadFromJsonAsync<SubscribeResponse>();
            Assert.AreEqual(current, body!.Subscription);
        }
        Assert.AreEqual(1099L, current.Plan.PriceInCents);
        Assert.AreEqual("active", current.State);
        Assert.AreEqual(DateTimeOffset.Parse("2028-06-04T11:20:00-04:00"), current.NextBillingAt);
        Assert.AreEqual(1, _maxio.CustomerWrites);
        Assert.AreEqual(1, _maxio.SubscriptionWrites);
        Assert.AreEqual("demouser@microsoft.com", _maxio.Email);
        Assert.AreEqual("remittance", _maxio.CollectionMethod);
        Assert.IsFalse(string.IsNullOrEmpty(_maxio.SubscriptionReference));

        await LoginAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await MineAsync()).Subscriptions.Count);
        _maxio.WrongCustomer = true;
        await LoginAsync();
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
    }

    [TestMethod]
    public async Task ReconcilesCustomerRaceAndLostSignupWithoutReposting()
    {
        await LoginAsync();
        _maxio.CustomerRace = true;
        _maxio.LoseSignupResponse = true;
        _maxio.RelationshipInvoicing = false;
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual("invoice", _maxio.CollectionMethod);
        Assert.AreEqual(1, _maxio.CustomerWrites);
        Assert.AreEqual(1, _maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task SecondPlanOnLaterPageReusesCustomer()
    {
        await LoginAsync();
        _maxio.Paginate = true;
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync("plan-1")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync("last")).StatusCode);
        Assert.AreEqual(2, (await MineAsync()).Subscriptions.Count);
        Assert.AreEqual(1, _maxio.CustomerWrites);
        Assert.AreEqual(2, _maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task IncompleteHistoryBlocksWritesAndCanceledPlanGetsNewReference()
    {
        await LoginAsync();
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync()).StatusCode);
        var firstReference = _maxio.SubscriptionReference;

        _maxio.IncompleteHistory = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _maxio.SubscriptionWrites);

        _maxio.IncompleteHistory = false;
        _maxio.FirstCanceled = true;
        Assert.IsNull((await MineAsync()).Subscriptions.Single().NextBillingAt);
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync()).StatusCode);
        Assert.AreNotEqual(firstReference, _maxio.SubscriptionReference);
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(2, _maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ErrorsAreSanitizedAndRejectedSignupCanBeRetried()
    {
        await LoginAsync();
        _maxio.SiteError = HttpStatusCode.TooManyRequests;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private billing message"));
        _maxio.SiteError = null;
        _maxio.RejectSignup = true;
        response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private billing message"));
        _maxio.RejectSignup = false;
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _maxio.CustomerWrites);
    }
}
