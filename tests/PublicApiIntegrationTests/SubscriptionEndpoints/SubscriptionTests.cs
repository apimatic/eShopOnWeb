using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private const string Plans = "api/subscription-plans";
    private const string Mine = "api/my-subscriptions";
    private const string Subscribe = "api/subscriptions";
    private readonly BillingHandler _handler = new();
    private WebApplicationFactory<Program> _host = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void SetUp()
    {
        var database = Guid.NewGuid().ToString();
        _host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                services.AddDbContext<AppIdentityDbContext>(o => o.UseInMemoryDatabase(database));
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => _handler);
            }));
        _client = _host.CreateClient(new() { BaseAddress = new Uri("https://localhost"), HandleCookies = false });
    }

    [TestCleanup]
    public void CleanUp()
    {
        _client.Dispose();
        _host.Dispose();
    }

    private async Task LoginAsync(string username = "demouser@microsoft.com")
    {
        var response = await _client.PostAsJsonAsync("api/authenticate",
            new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var login = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(login!.Result);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.Token);
    }

    private Task<HttpResponseMessage> EnrollAsync(string handle = "monthly") =>
        _client.PostAsJsonAsync(Subscribe, new { productHandle = handle });

    [TestMethod]
    public async Task RequiresJwtAndRejectsInvalidOrUnlistedPlansBeforeWriting()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await EnrollAsync()).StatusCode);
        await LoginAsync();
        foreach (var handle in new[] { " ", "outside", "retired", "unknown" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await EnrollAsync(handle)).StatusCode);
        var spoof = await _client.PostAsJsonAsync(Subscribe, new { productHandle = "monthly", customerId = 41 });
        Assert.AreEqual(HttpStatusCode.BadRequest, spoof.StatusCode);
        Assert.AreEqual(0, _handler.CustomerWrites + _handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task PagesAndFiltersCatalogAndReadsLiveAccountForOnlyTheOwner()
    {
        await LoginAsync();
        _handler.Paginate = true;
        var plan = (await _client.GetFromJsonAsync<PlansResponse>(Plans))!.Plans.Single();
        Assert.AreEqual(2, _handler.ProductReads);
        Assert.AreEqual(3100L, plan.PriceInCents);
        Assert.AreEqual("monthly", plan.Handle);
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<MySubscriptionsResponse>(Mine))!.Subscriptions.Count);
        var response = await EnrollAsync();
        response.EnsureSuccessStatusCode();
        var subscription = (await response.Content.ReadFromJsonAsync<SubscribeResponse>())!.Subscription;
        Assert.AreEqual(2500L, subscription.Plan.PriceInCents);
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual(new DateTimeOffset(2027, 4, 1, 12, 0, 0, TimeSpan.Zero), subscription.NextBillingDate);
        _handler.State = "paused";
        using (var scope = _host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
            db.BillingClaims.RemoveRange(await db.BillingClaims.ToListAsync());
            await db.SaveChangesAsync();
        }
        var current = (await _client.GetFromJsonAsync<MySubscriptionsResponse>(Mine))!.Subscriptions.Single();
        Assert.AreEqual("paused", current.State);
        Assert.AreEqual(subscription.Id, current.Id);
        (await EnrollAsync()).EnsureSuccessStatusCode();
        await LoginAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<MySubscriptionsResponse>(Mine))!.Subscriptions.Count);
        Assert.AreEqual(1, _handler.CustomerWrites);
        Assert.AreEqual(1, _handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConcurrentSubmissionsReserveEachWriteBeforeSending()
    {
        await LoginAsync();
        _handler.BlockWrites = true;
        var first = EnrollAsync();
        await _handler.CreatingCustomer.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(HttpStatusCode.Conflict, (await EnrollAsync()).StatusCode);
        _handler.ReleaseCustomer.SetResult();
        await _handler.CreatingSubscription.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(HttpStatusCode.Conflict, (await EnrollAsync()).StatusCode);
        _handler.ReleaseSubscription.SetResult();
        (await first).EnsureSuccessStatusCode();
        (await EnrollAsync()).EnsureSuccessStatusCode();
        Assert.AreEqual(1, _handler.CustomerWrites);
        Assert.AreEqual(1, _handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task LostCustomerAndSubscriptionResponsesAreReconciledWithoutResending()
    {
        await LoginAsync();
        _handler.DropCustomerResponse = _handler.DropSubscriptionResponse = true;
        (await EnrollAsync()).EnsureSuccessStatusCode();
        Assert.AreEqual(1, _handler.CustomerWrites);
        Assert.AreEqual(1, _handler.SubscriptionWrites);
        using var scope = _host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        Assert.AreEqual(2, await db.BillingClaims.CountAsync(c => c.ProviderId != null));
    }

    [TestMethod]
    public async Task UnconfirmedSubscriptionCannotBeSubmittedAgainWhileAwaitingVisibility()
    {
        await LoginAsync();
        _handler.DropSubscriptionResponse = _handler.HideSubscription = true;
        Assert.AreEqual(HttpStatusCode.Conflict, (await EnrollAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await EnrollAsync()).StatusCode);
        using var scope = _host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        Assert.AreEqual(1, await db.BillingClaims.CountAsync(c => c.ProviderId == null && c.ProductHandle != null));
        _handler.HideSubscription = false;
        (await EnrollAsync()).EnsureSuccessStatusCode();
        Assert.AreEqual(1, _handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task RefusalsReleaseClaimsAndErrorsNeverEchoProviderBodies()
    {
        await LoginAsync();
        _handler.FailLookup = true;
        var failed = await EnrollAsync();
        Assert.AreEqual(HttpStatusCode.BadGateway, failed.StatusCode);
        Assert.IsFalse((await failed.Content.ReadAsStringAsync()).Contains("private details"));
        Assert.AreEqual(0, _handler.CustomerWrites);
        _handler.FailLookup = false;
        _handler.RejectCustomer = true;
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await EnrollAsync()).StatusCode);
        _handler.RejectCustomer = false;
        _handler.RejectSubscription = true;
        var rejected = await EnrollAsync();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.IsFalse((await rejected.Content.ReadAsStringAsync()).Contains("private details"));
        _handler.RejectSubscription = false;
        (await EnrollAsync()).EnsureSuccessStatusCode();
        _handler.MalformedResponse = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _client.GetAsync(Plans)).StatusCode);
    }
}
