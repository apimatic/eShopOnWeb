using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    private readonly MaxioHandler _maxio = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Maxio:ApiKey"] = "test-key",
                    ["Maxio:Subdomain"] = "unused",
                    ["Maxio:BaseUrl"] = "https://billing.invalid/gateway",
                    ["Maxio:ProductFamilyHandle"] = "membership"
                }));
            builder.ConfigureTestServices(services => services.AddHttpClient<MaxioClient>()
                .ConfigurePrimaryHttpMessageHandler(() => _maxio));
        });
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
        var response = await _client.PostAsJsonAsync("/api/authenticate",
            new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var auth = await response.Content.ReadFromJsonAsync<JsonElement>();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            auth.GetProperty("token").GetString());
    }

    private Task<HttpResponseMessage> SubscribeAsync(string productHandle = "club") =>
        _client.PostAsJsonAsync("/api/subscriptions", new { productHandle });

    private async Task<IReadOnlyList<SubscriptionDetails>> MineAsync() =>
        (await _client.GetFromJsonAsync<ListMySubscriptionsResponse>("/api/my-subscriptions"))!.Subscriptions;

    [TestMethod]
    public async Task AllRoutesRequireBearerAuthentication()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
    }

    [TestMethod]
    public async Task OnlyOffersEligibleFamilyProductsAcrossPagesAndRejectsSpoofedIdentity()
    {
        await LoginAsync();
        var plans = await _client.GetFromJsonAsync<ListSubscriptionPlansResponse>("/api/subscription-plans");
        Assert.AreEqual(new SubscriptionPlan("club", "Club", 1234, "CAD", 3, "month"), plans!.Plans.Single());
        foreach (var handle in new[] { "archived", "foreign", "unknown", "card" })
            Assert.AreEqual(HttpStatusCode.NotFound, (await SubscribeAsync(handle)).StatusCode);

        Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(" ")).StatusCode);
        var spoof = await _client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "club", customerId = 91 });
        Assert.AreEqual(HttpStatusCode.BadRequest, spoof.StatusCode);
        Assert.AreEqual(0, _maxio.CustomerPosts);
    }

    [TestMethod]
    public async Task ConcurrentSignupAndReplayReturnOneEnrollmentAndLiveAccountDetails()
    {
        await LoginAsync();
        Assert.AreEqual(0, (await MineAsync()).Count);
        Assert.AreEqual(0, _maxio.CustomerPosts);

        var results = await Task.WhenAll(SubscribeAsync(), SubscribeAsync());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK },
            results.Select(r => r.StatusCode).ToArray());
        foreach (var result in results)
        {
            var body = await result.Content.ReadFromJsonAsync<JsonElement>();
            Assert.AreEqual(72, body.GetProperty("subscription").GetProperty("id").GetInt32());
        }
        Assert.AreEqual("demouser@microsoft.com", _maxio.Email);
        var posts = (_maxio.CustomerPosts, _maxio.SubscriptionPosts);
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(posts, (_maxio.CustomerPosts, _maxio.SubscriptionPosts));

        _maxio.State = "past_due";
        var subscription = (await MineAsync()).Single();
        Assert.AreEqual("past_due", subscription.State);
        Assert.AreEqual(1100L, subscription.Plan.PriceInCents);
        Assert.AreEqual(DateTimeOffset.Parse("2030-03-10T12:00:00-04:00"), subscription.NextBillingDate);

        await LoginAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await MineAsync()).Count);
        await LoginAsync();
        _maxio.WrongOwner = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
    }

    [TestMethod]
    public async Task ReconcilesBothDuplicateReferencesAndWaitsForPendingEnrollment()
    {
        await LoginAsync();
        _maxio.SimulateRace = true;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var details = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
        Assert.AreEqual("active", details.GetProperty("state").GetString());
        Assert.IsNotNull(details.GetProperty("nextBillingDate").GetString());
        Assert.AreEqual(2, _maxio.SubscriptionReads);
        Assert.AreEqual(1, _maxio.CustomerPosts);
        Assert.AreEqual(1, _maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task RealValidationFailureIsNotAReplayAndRetryReusesCustomer()
    {
        await LoginAsync();
        _maxio.RejectEnrollment = true;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private response"));
        _maxio.RejectEnrollment = false;
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _maxio.CustomerPosts);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Unauthorized, HttpStatusCode.BadGateway)]
    [DataRow(HttpStatusCode.TooManyRequests, HttpStatusCode.ServiceUnavailable)]
    [DataRow(HttpStatusCode.InternalServerError, HttpStatusCode.BadGateway)]
    public async Task UpstreamFailuresAreSanitizedAndNeverTreatedAsMissingCustomers(HttpStatusCode upstream,
        HttpStatusCode expected)
    {
        await LoginAsync();
        _maxio.Failure = upstream;
        var response = await _client.GetAsync("/api/my-subscriptions");
        Assert.AreEqual(expected, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private response"));
        Assert.AreEqual(0, _maxio.CustomerPosts);
    }
}
