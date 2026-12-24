using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private readonly BillingStub _stub = new();
    private readonly string _db = Guid.NewGuid().ToString();
    private readonly TestClock _clock = new();
    private readonly FailConfirmation _save = new();
    private WebApplicationFactory<Program> _host = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Start()
    {
        var identity = Guid.NewGuid().ToString();
        _host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddSingleton<TimeProvider>(_clock);
            services.AddScoped(_ => new DbContextOptionsBuilder<CatalogContext>()
                .UseInMemoryDatabase(_db).AddInterceptors(_save).Options);
            services.AddScoped(_ => new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(identity).Options);
            services.AddHttpClient(nameof(MaxioAdvancedBilling.MaxioAdvancedBillingClient))
                .ConfigurePrimaryHttpMessageHandler(() => _stub);
        }));
        _client = _host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
    }

    [TestCleanup]
    public void Stop()
    {
        _client?.Dispose();
        _host.Dispose();
    }

    private Task<HttpResponseMessage> Subscribe(string handle = "monthly") =>
        _client.PostAsJsonAsync("api/subscriptions", new { productHandle = handle, userId = "admin", customerId = 333 });

    private async Task<SubscriptionAccount> Account() => (await _client.GetFromJsonAsync<SubscriptionAccount>("api/my-subscriptions"))!;

    [TestMethod]
    public async Task RequiresBearerForEveryOperation()
    {
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, _stub.Pages);
    }

    [TestMethod]
    public async Task OnlyOffersEligibleFamilyPlansIncludingLaterPages()
    {
        var plans = (await _client.GetFromJsonAsync<PlansResponse>("api/subscription-plans"))!.Plans;
        Assert.AreEqual(2, _stub.Pages);
        Assert.AreEqual(1, plans.Count);
        Assert.AreEqual(new SubscriptionPlan("monthly", "Monthly", 1500, "EUR", 1, "month"), plans[0]);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Subscribe(" ")).StatusCode);
        foreach (var handle in new[] { "other1", "old", "missing" })
            Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await Subscribe(handle)).StatusCode);
        Assert.AreEqual(0, _stub.CustomerPosts);
        Assert.AreEqual(0, _stub.SubscriptionPosts);
    }

    [TestMethod]
    public async Task CatalogLimitPreventsPartialValidation()
    {
        _stub.RepeatPage = true;
        var result = await Subscribe();
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, result.StatusCode);
        StringAssert.Contains(await result.Content.ReadAsStringAsync(), "catalog_incomplete");
        Assert.IsTrue(_stub.Pages <= 50);
        Assert.AreEqual(0, _stub.CustomerPosts);
    }

    [TestMethod]
    public async Task RejectsNonSandboxSiteBeforeWrites()
    {
        _stub.Sandbox = false;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await Subscribe()).StatusCode);
        Assert.AreEqual(0, _stub.CustomerPosts);
    }

    [TestMethod]
    public async Task EnrollmentIsScopedToShopperAndRefreshesFromBilling()
    {
        Assert.AreEqual(0, (await Account()).Subscriptions.Count);
        var result = await Subscribe();
        Assert.AreEqual(HttpStatusCode.Created, result.StatusCode);
        var summary = (await result.Content.ReadFromJsonAsync<SubscribeResponse>())!.Subscription;
        Assert.AreEqual("demouser@microsoft.com", _stub.CustomerEmail);
        Assert.AreEqual("remittance", _stub.Collection);
        Assert.AreEqual(1400, summary.Plan.PriceInCents);
        Assert.AreEqual(DateTimeOffset.Parse("2030-03-01T12:00:00Z"), summary.NextBillingDate);
        Assert.AreEqual(summary, (await Account()).Subscriptions[0]);
        _stub.State = "new_provider_state";
        Assert.AreEqual(_stub.State, (await Account()).Subscriptions[0].State);
        _stub.WrongOwner = true;
        Assert.AreEqual(HttpStatusCode.Conflict, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(0, (await Account()).Subscriptions.Count);
    }

    [TestMethod]
    [DataRow("customer")]
    [DataRow("subscription")]
    public async Task ParallelDoubleClickClaimsBeforeDispatch(string resource)
    {
        _stub.HoldWrite = resource;
        var first = Subscribe();
        await _stub.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        try { Assert.AreEqual(HttpStatusCode.Accepted, (await Subscribe()).StatusCode); }
        finally { _stub.Resume.TrySetResult(); }
        Assert.AreEqual(HttpStatusCode.Created, (await first).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _stub.CustomerPosts);
        Assert.AreEqual(1, _stub.SubscriptionPosts);
    }

    [TestMethod]
    [DataRow("customer")]
    [DataRow("subscription")]
    [DataRow("malformed")]
    public async Task ReconcilesLostWriteReplyWithoutResending(string resource)
    {
        _stub.LoseReply = resource;
        var result = await Subscribe();
        result.EnsureSuccessStatusCode();
        Assert.AreEqual(77, (await result.Content.ReadFromJsonAsync<SubscribeResponse>())!.Subscription.Id);
        Assert.IsFalse((await Account()).Pending);
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _stub.CustomerPosts);
        Assert.AreEqual(1, _stub.SubscriptionPosts);
    }

    [TestMethod]
    public async Task UnknownOutcomeRemainsClaimedWhileLookupMisses()
    {
        _stub.LoseReply = "subscription";
        _stub.HideSubscription = true;
        Assert.AreEqual(HttpStatusCode.Accepted, (await Subscribe()).StatusCode);
        Assert.IsTrue((await Account()).Pending);
        Assert.AreEqual(HttpStatusCode.Accepted, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _stub.SubscriptionPosts);
    }

    [TestMethod]
    [DataRow("{\"errors\":[\"private upstream text\"]}")]
    [DataRow("malformed private upstream text")]
    public async Task DefiniteRefusalReleasesOnlyTheEnrollmentClaim(string error)
    {
        _stub.RejectSignup = new(HttpStatusCode.UnprocessableEntity) { Content = new StringContent(error) };
        var result = await Subscribe();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, result.StatusCode);
        Assert.IsFalse((await result.Content.ReadAsStringAsync()).Contains("private"));
        _stub.RejectSignup = null;
        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _stub.CustomerPosts);
        Assert.AreEqual(2, _stub.SubscriptionPosts);
    }

    [TestMethod]
    [DataRow(401, 502)]
    [DataRow(429, 503)]
    [DataRow(200, 502)]
    public async Task SanitizesProviderErrors(int upstream, int expected)
    {
        _stub.SiteFailure = () => new HttpResponseMessage((HttpStatusCode)upstream) { Content = new StringContent("private") };
        var result = await Subscribe();
        Assert.AreEqual(expected, (int)result.StatusCode);
        Assert.IsFalse((await result.Content.ReadAsStringAsync()).Contains("private"));
        Assert.AreEqual(0, _stub.CustomerPosts);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RestartRecoversDelayedOrLocallyUnconfirmedWrite(bool failSave)
    {
        _save.Enabled = failSave;
        _stub.LoseReply = failSave ? null : "subscription";
        _stub.HideSubscription = !failSave;
        var result = await Subscribe();
        Assert.AreEqual(failSave ? HttpStatusCode.Created : HttpStatusCode.Accepted, result.StatusCode);
        Assert.IsTrue((await Account()).Pending);
        Stop();
        _clock.Advance = TimeSpan.FromMinutes(1);
        _stub.HideSubscription = false;
        Start();
        var account = await Account();
        for (var i = 0; i < 20 && account.Pending; i++)
        {
            await Task.Delay(50);
            account = await Account();
        }
        Assert.IsFalse(account.Pending);
        Assert.AreEqual(77, account.Subscriptions[0].Id);
        Assert.AreEqual(1, _stub.SubscriptionPosts);
    }

    private sealed class TestClock : TimeProvider
    {
        public TimeSpan Advance { get; set; }
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + Advance;
    }

    private sealed class FailConfirmation : SaveChangesInterceptor
    {
        public bool Enabled { get; set; }
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Enabled)
            {
                foreach (var entry in eventData.Context!.ChangeTracker.Entries())
                {
                    if (entry.State != EntityState.Modified || entry.Property("ProductHandle").CurrentValue == null) continue;
                    Enabled = false;
                    throw new DbUpdateException("Confirmation interrupted");
                }
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }
}
