using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private readonly BillingHandler _billing = new();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        var identityStore = Guid.NewGuid().ToString();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Maxio:ApiKey", Guid.NewGuid().ToString())
                .UseSetting("Maxio:BaseUrl", "https://billing.invalid/test")
                .UseSetting("Maxio:ProductFamilyHandle", "books")
                .ConfigureServices(services =>
                {
                    services.AddScoped(_ => new DbContextOptionsBuilder<AppIdentityDbContext>()
                        .UseInMemoryDatabase(identityStore).Options);
                    services.AddHttpClient(nameof(MaxioAdvancedBillingClient))
                        .ConfigurePrimaryHttpMessageHandler(() => _billing);
                });
        });
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = false
        });
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client?.Dispose();
        _factory.Dispose();
    }

    private async Task LoginAsync(string username = "demouser@microsoft.com")
    {
        var result = await _client.PostAsJsonAsync("/api/authenticate",
            new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var auth = await result.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(auth!.Result);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
    }

    private Task<HttpResponseMessage> SubscribeAsync(string handle = "reader") =>
        _client.PostAsJsonAsync("/api/subscriptions", new { productHandle = handle, customerId = 999, email = "ignored" });

    [TestMethod]
    public async Task RequiresBearerForAllThreeRoutes()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, _billing.Calls);
    }

    [TestMethod]
    public async Task RejectsUnavailableHandlesBeforeAnyWrite()
    {
        await LoginAsync();
        foreach (var handle in new[] { " ", "other", "archived", "card-required", "outsider" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(handle)).StatusCode);

        Assert.AreEqual(0, _billing.CustomerWrites);
        Assert.AreEqual(0, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task UsesConfiguredCatalogAndReturnsLiveAccountDetailsForOnlyThisShopper()
    {
        await LoginAsync();
        var plans = (await _client.GetFromJsonAsync<JsonElement>("/api/subscription-plans")).GetProperty("plans");
        Assert.AreEqual(1, plans.GetArrayLength());
        Assert.AreEqual(4075L, plans[0].GetProperty("priceInCents").GetInt64());
        Assert.AreEqual(0, (await MineAsync()).GetArrayLength());

        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
        Assert.AreEqual("reader", result.GetProperty("plan").GetProperty("handle").GetString());
        Assert.AreEqual("active", result.GetProperty("state").GetString());
        Assert.AreEqual(2030, result.GetProperty("nextBillingDate").GetDateTimeOffset().Year);
        Assert.AreEqual("demouser@microsoft.com", _billing.Email);
        Assert.AreEqual("remittance", _billing.Collection);
        Assert.AreEqual(42, _billing.CustomerId);
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);

        _billing.State = "paused";
        Assert.AreEqual("paused", (await MineAsync())[0].GetProperty("state").GetString());
        await LoginAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await MineAsync()).GetArrayLength());
    }

    private async Task<JsonElement> MineAsync() =>
        (await _client.GetFromJsonAsync<JsonElement>("/api/my-subscriptions")).GetProperty("subscriptions");

    [TestMethod]
    public async Task ConcurrentRequestsOnlyWriteOnce()
    {
        await LoginAsync();
        _billing.DelayWrites = true;
        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => SubscribeAsync()));
        Assert.IsTrue(responses.All(r => r.IsSuccessStatusCode));
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
        Assert.AreEqual(1, (await MineAsync()).GetArrayLength());
    }

    [TestMethod]
    public async Task RecoversLostCustomerAndSubscriptionResponses()
    {
        await LoginAsync();
        _billing.DropResponses = true;
        var result = await SubscribeAsync();
        Assert.IsTrue(result.StatusCode is HttpStatusCode.OK or HttpStatusCode.Created);
        Assert.AreEqual(1, (await MineAsync()).GetArrayLength());
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ReconcilesDelayedConfirmationWithoutAnotherPost()
    {
        await LoginAsync();
        _billing.HideSubscription = true;
        _billing.DropResponses = true;
        Assert.AreEqual(HttpStatusCode.Accepted, (await SubscribeAsync()).StatusCode);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var pending = await db.BillingClaims.SingleAsync(c => c.ProviderId == null);
        pending.NextCheckAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();

        _billing.HideSubscription = false;
        var worker = _factory.Services.GetServices<IHostedService>().OfType<BillingReconciliation>().Single();
        await worker.CheckPendingAsync(default);
        await db.Entry(pending).ReloadAsync();
        Assert.AreEqual(57, pending.ProviderId);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task AcceptsAPlanOnlyOnTheSecondPage()
    {
        await LoginAsync();
        _billing.FullFirstPage = true;
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync()).StatusCode);
    }

    [TestMethod]
    public async Task DoesNotRepeatAnUnconfirmedWrite()
    {
        await LoginAsync();
        _billing.SubscriptionError = HttpStatusCode.ServiceUnavailable;
        Assert.AreEqual(HttpStatusCode.Accepted, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Accepted, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ReleasesClaimOnValidationFailureWithoutLeakingDetails()
    {
        await LoginAsync();
        _billing.SubscriptionError = HttpStatusCode.UnprocessableEntity;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private details"));
        _billing.SubscriptionError = null;
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(2, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task MalformedCustomerLookupsNeverAuthorizeCreation()
    {
        await LoginAsync();
        _billing.MalformedLookup = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(0, _billing.CustomerWrites);
    }
}
