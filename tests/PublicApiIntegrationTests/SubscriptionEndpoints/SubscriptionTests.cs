using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private readonly BillingHandler _provider = new();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        var database = Guid.NewGuid().ToString();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase(database));
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => _provider);
            }));
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client?.Dispose();
        _factory?.Dispose();
    }

    private Task<HttpResponseMessage> Subscribe(string productHandle = "quarterly") =>
        _client.PostAsJsonAsync("/api/subscriptions", new { productHandle });

    [TestMethod]
    public async Task RequiresBearerEvenWithIdentityCookie()
    {
        _client.DefaultRequestHeaders.Authorization = null;
        using var login = await _client.PostAsJsonAsync("/api/authenticate",
            new { username = "demouser@microsoft.com", password = AuthorizationConstants.DEFAULT_PASSWORD });
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe()).StatusCode);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe()).StatusCode);
    }

    [TestMethod]
    public async Task FiltersCatalogAndRejectsInvalidRequestsBeforeWriting()
    {
        var plans = await _client.GetFromJsonAsync<PlansResponse>("/api/subscription-plans");
        Assert.AreEqual(1, plans!.Plans.Count);
        Assert.AreEqual(new SubscriptionPlan("quarterly", "Test plan", 1234, 3, "month"), plans.Plans[0]);
        StringAssert.StartsWith(_provider.LastCatalogUrl!, "https://billing.invalid/proxy/");
        foreach (var handle in new[] { " ", "foreign", "hidden", "missing" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await Subscribe(handle)).StatusCode);
        var forged = await _client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "quarterly", customerId = 1 });
        Assert.AreEqual(HttpStatusCode.BadRequest, forged.StatusCode);
        Assert.AreEqual(0, _provider.CustomerWrites);
        Assert.AreEqual(0, _provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ReadsAllPagesAndRetriesReads()
    {
        _provider.MultiplePages = _provider.RetryCatalog = true;
        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe()).StatusCode);
        Assert.AreEqual(3, _provider.CatalogReads);
    }

    [TestMethod]
    public async Task ReportsMalformedSuccessWithoutLeakingProviderDetails()
    {
        _provider.InvalidCatalog = true;
        var response = await Subscribe();
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("MaxioAdvancedBilling"));
        Assert.AreEqual(0, _provider.CustomerWrites);
    }

    [TestMethod]
    public async Task LostResponsesAreReconciledAndAccountReadsAreLiveAndIsolated()
    {
        _provider.DropCustomerResponse = _provider.DropSubscriptionResponse = true;
        var response = await Subscribe();
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<ShopperSubscription>();
        Assert.AreEqual("demouser@microsoft.com", _provider.CustomerEmail);
        Assert.AreEqual("quarterly", _provider.ProductHandle);
        Assert.AreEqual("CAD", created!.Currency);
        Assert.AreEqual(DateTimeOffset.Parse("2030-04-01T06:00:00+00:00"), created.NextBillingDate);
        Assert.AreEqual("active", created.State);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
            Assert.AreEqual(2, await db.BillingClaims.CountAsync(c => c.ProviderId != null));
            db.BillingClaims.RemoveRange(db.BillingClaims);
            await db.SaveChangesAsync();
        }
        _provider.State = "paused";
        var mine = await _client.GetFromJsonAsync<SubscriptionsResponse>("/api/my-subscriptions");
        Assert.AreEqual(created with { State = "paused" }, mine!.Subscriptions[0]);
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _provider.CustomerWrites);
        Assert.AreEqual(1, _provider.SubscriptionWrites);
        _provider.WrongOwner = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<SubscriptionsResponse>("/api/my-subscriptions"))!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task RejectionReleasesOnlySubscriptionClaim()
    {
        _provider.RejectSubscription = true;
        var rejected = await Subscribe();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.IsFalse((await rejected.Content.ReadAsStringAsync()).Contains("private provider detail"));
        _provider.RejectSubscription = false;
        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _provider.CustomerWrites);
        Assert.AreEqual(2, _provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task UnknownWriteStaysPendingWithoutResending()
    {
        _provider.MissingWrite = true;
        Assert.AreEqual(HttpStatusCode.Accepted, (await Subscribe()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Accepted, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _provider.SubscriptionWrites);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ConcurrentRequestsCannotPassTheSameClaim(bool pauseCustomer)
    {
        var pause = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (pauseCustomer)
            _provider.PauseCustomer = pause;
        else
            _provider.PauseSubscription = pause;

        var first = Subscribe();
        try
        {
            var started = pauseCustomer ? _provider.CustomerStarted : _provider.SubscriptionStarted;
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var second = await Subscribe().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(HttpStatusCode.Accepted, second.StatusCode);
        }
        finally
        {
            pause.TrySetResult();
        }
        Assert.AreEqual(HttpStatusCode.Created, (await first).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _provider.CustomerWrites);
        Assert.AreEqual(1, _provider.SubscriptionWrites);
    }
}
