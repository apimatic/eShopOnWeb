using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public sealed class SubscriptionTests
{
    private readonly BillingHandler _provider = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        var database = Guid.NewGuid().ToString();
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddScoped(_ => new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(database).Options);
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => _provider);
        }));
        _client = _app.CreateClient(new() { BaseAddress = new Uri("https://localhost"), HandleCookies = false });
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client.Dispose();
        _app.Dispose();
    }

    private async Task LoginAsync(string username = "demouser@microsoft.com")
    {
        var response = await _client.PostAsJsonAsync("api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var auth = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(auth!.Result);
        _client.DefaultRequestHeaders.Authorization = new("Bearer", auth.Token);
    }

    private Task<HttpResponseMessage> SubscribeAsync(string? productHandle = "offered") =>
        _client.PostAsJsonAsync("api/subscriptions", new { productHandle, email = "spoof@example.org", customerId = 777 });

    [TestMethod]
    public async Task RequiresBearerForAllRoutes()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, _provider.Requests);
    }

    [TestMethod]
    public async Task OnlyOfferedHandlesCanBePurchased()
    {
        await LoginAsync();
        var plans = await _client.GetFromJsonAsync<SubscriptionPlansResponse>("api/subscription-plans");
        Assert.AreEqual("offered", plans!.Plans.Single().ProductHandle);
        foreach (var handle in new[] { null, " ", "unknown", "other", "archived", "card-only" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(handle)).StatusCode);
        Assert.AreEqual(0, _provider.CustomerWrites + _provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task CatalogAdvancesPagesAndDoesNotEnrollFromATruncatedList()
    {
        await LoginAsync();
        _provider.FullPages = 1;
        var plans = await _client.GetFromJsonAsync<SubscriptionPlansResponse>("api/subscription-plans");
        Assert.AreEqual("offered", plans!.Plans.Single().ProductHandle);
        Assert.AreEqual(2, _provider.CatalogPages);
        _provider.FullPages = 20;
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(22, _provider.CatalogPages);
        Assert.AreEqual(0, _provider.CustomerWrites + _provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task DoubleClickAndReplayProduceOneSubscriptionAndReadLiveAccountState()
    {
        await LoginAsync();
        var responses = await Task.WhenAll(SubscribeAsync(), SubscribeAsync());
        foreach (var response in responses.Append(await SubscribeAsync()))
        {
            response.EnsureSuccessStatusCode();
            var result = (await response.Content.ReadFromJsonAsync<SubscribeResponse>())!.Subscription;
            Assert.AreEqual(95, result.Id);
            Assert.AreEqual(1250L, result.Plan.PriceInCents);
            Assert.AreEqual("CAD", result.Currency);
            Assert.AreEqual("active", result.State);
            Assert.AreEqual(DateTimeOffset.Parse("2028-04-01T06:00:00Z"), result.NextBillingDate);
        }
        Assert.AreEqual("demouser@microsoft.com", _provider.CustomerEmail);
        Assert.AreEqual(1, _provider.CustomerWrites);
        Assert.AreEqual(1, _provider.SubscriptionWrites);
        _provider.State = "paused";
        var mine = await _client.GetFromJsonAsync<MySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual("paused", mine!.Subscriptions.Single().State);
        _provider.WrongOwner = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        await LoginAsync("admin@microsoft.com");
        var other = await _client.GetFromJsonAsync<MySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(0, other!.Subscriptions.Count);
    }

    [TestMethod]
    [DataRow(true, false, false)]
    [DataRow(false, true, false)]
    [DataRow(false, false, true)]
    public async Task RecoversLostRepliesByReference(bool customer, bool subscription, bool malformed)
    {
        await LoginAsync();
        _provider.LoseCustomerReply = customer;
        _provider.LoseSubscriptionReply = subscription;
        _provider.MalformedSignup = malformed;
        (await SubscribeAsync()).EnsureSuccessStatusCode();
        Assert.AreEqual(1, _provider.CustomerWrites);
        Assert.AreEqual(1, _provider.SubscriptionWrites);
        using var scope = _app.Services.CreateScope();
        var claims = scope.ServiceProvider.GetRequiredService<CatalogContext>().BillingClaims;
        CollectionAssert.AreEquivalent(new int?[] { 42, 95 }, claims.Select(c => c.ProviderId).ToArray());
    }

    [TestMethod]
    public async Task UnconfirmedWriteIsNotResentWhenLookupMisses()
    {
        await LoginAsync();
        _provider.LoseSubscriptionReply = _provider.HideSubscription = true;
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await SubscribeAsync()).StatusCode);
        _provider.HideSubscription = false;
        (await SubscribeAsync()).EnsureSuccessStatusCode();
        Assert.AreEqual(1, _provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task InvalidLookupCannotTriggerCreationAndRejectionReleasesClaim()
    {
        await LoginAsync();
        _provider.MalformedLookup = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(0, _provider.CustomerWrites);
        _provider.MalformedLookup = false;
        _provider.RejectSignup = true;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private provider detail"));
        _provider.RejectSignup = false;
        (await SubscribeAsync()).EnsureSuccessStatusCode();
        Assert.AreEqual(1, _provider.CustomerWrites);
        Assert.AreEqual(2, _provider.SubscriptionWrites);
    }
}
