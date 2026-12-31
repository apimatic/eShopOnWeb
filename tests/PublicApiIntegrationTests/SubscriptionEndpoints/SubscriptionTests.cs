using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private readonly BillingStub _billing = new();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Start()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Maxio:ApiKey", "unused-test-key")
                .UseSetting("Maxio:BaseUrl", "https://billing.invalid/stub")
                .UseSetting("Maxio:ProductFamilyHandle", "memberships");
            builder.ConfigureServices(services =>
            {
                var database = Guid.NewGuid().ToString();
                services.AddScoped(_ => new DbContextOptionsBuilder<AppIdentityDbContext>()
                    .UseInMemoryDatabase(database).Options);
                services.AddHttpClient(nameof(MaxioAdvancedBillingClient))
                    .ConfigurePrimaryHttpMessageHandler(() => _billing);
            });
        });
        _client = _factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
    }

    [TestCleanup]
    public void Stop()
    {
        _client?.Dispose();
        _factory.Dispose();
    }

    private async Task SignInAsync(string name = "demouser")
    {
        var response = await _client.PostAsJsonAsync("/api/authenticate",
            new { username = $"{name}@microsoft.com", password = AuthorizationConstants.DEFAULT_PASSWORD });
        var authentication = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(authentication!.Result);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authentication.Token);
    }

    private Task<HttpResponseMessage> SubscribeAsync(string handle = "monthly") =>
        _client.PostAsJsonAsync("/api/subscriptions", new { productHandle = handle });

    private async Task<MySubscriptionsResponse> MineAsync() =>
        (await _client.GetFromJsonAsync<MySubscriptionsResponse>("/api/my-subscriptions"))!;

    [TestMethod]
    public async Task RequiresBearerEvenWithIdentityCookie()
    {
        await SignInAsync();
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, _billing.CatalogReads);
    }

    [TestMethod]
    public async Task OffersOnlyCurrentFamilyAndRejectsUntrustedInputBeforeWrites()
    {
        await SignInAsync();
        _billing.RetryRead = true;
        var plans = await _client.GetFromJsonAsync<ListPlansResponse>("/api/subscription-plans");
        Assert.AreEqual(2, _billing.CatalogReads);
        Assert.AreEqual("monthly", plans!.Plans.Single().Handle);
        foreach (var handle in new[] { "foreign", "old", "", "unknown" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(handle)).StatusCode);
        var forged = await _client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "monthly", userId = "other" });
        Assert.AreEqual(HttpStatusCode.BadRequest, forged.StatusCode);
        Assert.AreEqual(0, _billing.CustomerWrites);
        Assert.AreEqual(0, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task SimultaneousClicksCreateOnceAndAccountReflectsRemoteChangesWithoutLocalClaims()
    {
        await SignInAsync();
        Assert.AreEqual(0, (await MineAsync()).Subscriptions.Count);
        var responses = await Task.WhenAll(SubscribeAsync(), SubscribeAsync());
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        foreach (var response in responses)
        {
            var sub = (await response.Content.ReadFromJsonAsync<SubscribeResponse>())!.Subscription;
            Assert.AreEqual(73, sub.Id);
            Assert.AreEqual(1234L, sub.Plan.PriceInCents);
            Assert.AreEqual("active", sub.State);
            Assert.AreEqual(DateTimeOffset.Parse("2027-02-01T00:00:00Z"), sub.NextBillingDate);
        }
        Assert.AreEqual("demouser@microsoft.com", _billing.Email);
        Assert.IsFalse(string.IsNullOrWhiteSpace(_billing.Reference));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var claims = db.BillingClaims.ToArray();
        CollectionAssert.AreEquivalent(new int?[] { 41, 73 }, claims.Select(c => c.ProviderId).ToArray());
        db.RemoveRange(claims);
        await db.SaveChangesAsync();

        _billing.State = "past_due";
        Assert.AreEqual("past_due", (await MineAsync()).Subscriptions.Single().State);
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
        await SignInAsync("admin");
        Assert.AreEqual(0, (await MineAsync()).Subscriptions.Count);
    }

    [DataTestMethod]
    [DataRow("customer")]
    [DataRow("subscription")]
    public async Task ReconcilesLostResponseBeforeReturning(string operation)
    {
        await SignInAsync();
        _billing.DropResponseFor = operation;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(73, (await response.Content.ReadFromJsonAsync<SubscribeResponse>())!.Subscription.Id);
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task DefiniteRefusalIsSanitizedAndReleasesOnlyEnrollmentClaim()
    {
        await SignInAsync();
        _billing.RejectSubscription = HttpStatusCode.UnprocessableEntity;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private provider response"));
        _billing.RejectSubscription = null;
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(2, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task MissingConfirmationNeverAutomaticallyReplaysWrite()
    {
        await SignInAsync();
        _billing.RejectSubscription = HttpStatusCode.ServiceUnavailable;
        Assert.AreEqual(HttpStatusCode.Accepted, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Accepted, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task NeverReturnsMalformedOrTruncatedCatalog(bool malformed)
    {
        await SignInAsync();
        _billing.MalformedCatalog = malformed;
        _billing.FullPages = !malformed;
        var response = await _client.GetAsync("/api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.AreEqual(malformed ? 1 : 25, _billing.CatalogReads);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private provider response"));
    }
}
