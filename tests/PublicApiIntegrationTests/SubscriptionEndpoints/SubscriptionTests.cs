using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public sealed class SubscriptionTests
{
    private readonly BillingStub _billing = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Start()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            var database = Guid.NewGuid().ToString();
            services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
            services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase(database));
            services.AddHttpClient(nameof(MaxioAdvancedBillingClient)).ConfigurePrimaryHttpMessageHandler(() => _billing);
        }));
        _client = _app.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
    }

    [TestCleanup]
    public void Stop() => _app.Dispose();

    private async Task AuthenticateAsync(string username = "demouser@microsoft.com")
    {
        var response = await _client.PostAsJsonAsync("api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var token = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    private Task<HttpResponseMessage> Subscribe(string productHandle = "first") =>
        _client.PostAsJsonAsync("api/subscriptions", new { productHandle });

    private async Task<JsonElement> Mine() =>
        (await _client.GetFromJsonAsync<JsonElement>("api/my-subscriptions")).GetProperty("subscriptions");

    [TestMethod]
    public async Task RequiresBearerEvenWithAuthenticationCookie()
    {
        await AuthenticateAsync();
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe()).StatusCode);
        Assert.AreEqual(0, _billing.Requests);
    }

    [TestMethod]
    public async Task OnlyOffersLiveFamilyAndRejectsInvalidInputsBeforeWriting()
    {
        await AuthenticateAsync();
        _billing.FullFirstPage = true;
        var result = await _client.GetFromJsonAsync<JsonElement>("api/subscription-plans");
        Assert.AreEqual(2, _billing.ProductPages);
        var plans = result.GetProperty("plans");
        Assert.AreEqual(2, plans.GetArrayLength());
        Assert.AreEqual(1234, plans[0].GetProperty("priceInCents").GetInt32());
        Assert.AreEqual(2, plans[0].GetProperty("interval").GetInt32());
        foreach (var handle in new[] { "foreign", "old", "FIRST", "", "missing" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await Subscribe(handle)).StatusCode);
        var spoof = await _client.PostAsJsonAsync("api/subscriptions", new { productHandle = "first", customerId = 17 });
        Assert.AreEqual(HttpStatusCode.BadRequest, spoof.StatusCode);
        Assert.AreEqual(0, _billing.CustomerPosts);
        Assert.AreEqual(0, _billing.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ReadsCurrentStateAndIsolatesAccountsEvenWithoutLocalClaims()
    {
        await AuthenticateAsync();
        Assert.AreEqual(0, (await Mine()).GetArrayLength());
        Assert.AreEqual(0, _billing.CustomerPosts);
        var first = await Subscribe();
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        var subscription = (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
        Assert.AreEqual("first", subscription.GetProperty("plan").GetProperty("handle").GetString());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(2031, subscription.GetProperty("nextBillingDate").GetDateTimeOffset().Year);
        Assert.AreEqual("demouser@microsoft.com", _billing.Email);
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
            Assert.AreEqual(2, db.BillingClaims.Count(c => c.ProviderId != null));
            db.BillingClaims.RemoveRange(db.BillingClaims);
            await db.SaveChangesAsync();
        }
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe("second")).StatusCode);
        _billing.State = "paused";
        _billing.NextDate = null;
        var mine = await Mine();
        Assert.AreEqual(2, mine.GetArrayLength());
        Assert.AreEqual("paused", mine[0].GetProperty("state").GetString());
        Assert.AreEqual(JsonValueKind.Null, mine[0].GetProperty("nextBillingDate").ValueKind);
        await AuthenticateAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await Mine()).GetArrayLength());
        Assert.AreEqual(1, _billing.CustomerPosts);
        Assert.AreEqual(2, _billing.SubscriptionPosts);
    }

    [DataTestMethod]
    [DataRow("wait-customer")]
    [DataRow("wait-subscription")]
    public async Task ParallelRequestsCannotBothWrite(string fault)
    {
        await AuthenticateAsync();
        _billing.Fault = fault;
        var first = Subscribe();
        await _billing.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            Assert.AreEqual(HttpStatusCode.Accepted, (await Subscribe().WaitAsync(TimeSpan.FromSeconds(5))).StatusCode);
        }
        finally { _billing.Release.TrySetResult(); }
        Assert.AreEqual(HttpStatusCode.OK, (await first).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _billing.CustomerPosts);
        Assert.AreEqual(1, _billing.SubscriptionPosts);
    }

    [DataTestMethod]
    [DataRow("lost-customer")]
    [DataRow("lost-subscription")]
    [DataRow("bad-success")]
    [DataRow("committed-503")]
    [DataRow("pending")]
    public async Task ReconcilesCommittedWriteOnLostResponse(string fault)
    {
        await AuthenticateAsync();
        _billing.Fault = fault;
        var response = await Subscribe();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var subscription = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _billing.CustomerPosts);
        Assert.AreEqual(1, _billing.SubscriptionPosts);
    }

    [TestMethod]
    public async Task CancellationDuringWriteKeepsClaim()
    {
        await AuthenticateAsync();
        _billing.Fault = "wait-subscription";
        using var cancel = new System.Threading.CancellationTokenSource();
        var request = _client.PostAsJsonAsync("api/subscriptions", new { productHandle = "first" }, cancel.Token);
        await _billing.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancel.Cancel();
        try
        {
            await request;
            Assert.Fail("Expected cancellation");
        }
        catch (OperationCanceledException) { }
        _billing.Fault = null;
        Assert.AreEqual(HttpStatusCode.Accepted, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _billing.SubscriptionPosts);
    }

    [TestMethod]
    public async Task DelayedConfirmationDoesNotTriggerAnotherCharge()
    {
        await AuthenticateAsync();
        _billing.Fault = "lost-subscription";
        _billing.HideSubscriptions = true;
        Assert.AreEqual(HttpStatusCode.Accepted, (await Subscribe()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Accepted, (await Subscribe()).StatusCode);
        _billing.HideSubscriptions = false;
        Assert.AreEqual(1, (await Mine()).GetArrayLength());
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _billing.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ReleasesRefusedClaimAndSanitizesErrors()
    {
        await AuthenticateAsync();
        foreach (var fault in new[] { "bad-lookup", "auth", "bad-page", "rejected" })
        {
            _billing.Fault = fault;
            var response = await Subscribe();
            Assert.AreEqual(fault == "rejected" ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.BadGateway, response.StatusCode);
            var text = await response.Content.ReadAsStringAsync();
            Assert.IsFalse(text.Contains("private body") || text.Contains("billing.invalid") || text.Contains("MaxioAdvancedBilling"));
        }
        _billing.Fault = null;
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _billing.CustomerPosts);
        Assert.AreEqual(2, _billing.SubscriptionPosts);
    }
}
