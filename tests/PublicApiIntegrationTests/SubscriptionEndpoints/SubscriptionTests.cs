using System;
using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public sealed class SubscriptionTests
{
    private readonly BillingStub _stub = new();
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
                .ConfigurePrimaryHttpMessageHandler(() => _stub);
        }));
        _client = _app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client.Dispose();
        _app.Dispose();
    }

    private async Task Login(string username = "demouser@microsoft.com")
    {
        var login = await _client.PostAsJsonAsync("api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var json = await login.Content.ReadFromJsonAsync<JsonElement>();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", json.GetProperty("token").GetString());
    }

    private Task<HttpResponseMessage> Subscribe(string productHandle = "gold") =>
        _client.PostAsJsonAsync("api/subscriptions", new { productHandle, customerId = 999, email = "spoof@example.invalid", userId = "someone-else" });

    [TestMethod]
    public void BlankCredentialPreventsStartup()
    {
        var config = new ConfigurationManager();
        config["Maxio:ApiKey"] = " ";
        config["Maxio:Subdomain"] = "stub";
        config["Maxio:ProductFamilyHandle"] = "family";
        Assert.ThrowsException<ValidationException>(() => new ServiceCollection().AddSubscriptionBilling(config));
    }

    [TestMethod]
    public async Task CookieIsNotBearerAuthentication()
    {
        await Login();
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.IsNull(_stub.Host);
    }

    [TestMethod]
    public async Task OnlyCurrentFamilyAndAvailablePlansCanBePurchased()
    {
        await Login();
        var catalog = await _client.GetFromJsonAsync<JsonElement>("api/subscription-plans");
        Assert.AreEqual(1, catalog.GetProperty("plans").GetArrayLength());
        Assert.AreEqual("gold", catalog.GetProperty("plans")[0].GetProperty("handle").GetString());
        Assert.AreEqual("billing.invalid", _stub.Host);
        Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("stub-credential:x")), _stub.Auth);
        foreach (var handle in new[] { " ", "old", "other-1", "unlisted", "Gold" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await Subscribe(handle)).StatusCode);
        var malformed = await _client.PostAsync("api/subscriptions", new StringContent("{", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.BadRequest, malformed.StatusCode);
        _stub.RepeatPage = true;
        var partial = await Subscribe();
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, partial.StatusCode);
        StringAssert.Contains(await partial.Content.ReadAsStringAsync(), "plan_catalog_incomplete");
        Assert.AreEqual(0, _stub.Customers);
        Assert.AreEqual(0, _stub.Subscriptions);
    }

    [TestMethod]
    public async Task ReplaysAreLiveAndIsolatedByAccount()
    {
        await Login();
        var result = await Subscribe();
        result.EnsureSuccessStatusCode();
        var subscription = (await result.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
        Assert.AreEqual(1375, subscription.GetProperty("plan").GetProperty("priceInCents").GetInt32());
        Assert.AreEqual("2031-01-10T12:00:00-05:00", subscription.GetProperty("nextBillingDate").GetString());
        Assert.AreEqual("demouser@microsoft.com", _stub.CustomerBody.GetProperty("email").GetString());
        Assert.AreEqual(42, _stub.SubscriptionBody.GetProperty("customer_id").GetInt32());
        Assert.AreEqual("gold", _stub.SubscriptionBody.GetProperty("product_handle").GetString());
        Assert.AreEqual("remittance", _stub.SubscriptionBody.GetProperty("payment_collection_method").GetString());
        _stub.State = "past_due";
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        var mine = await _client.GetFromJsonAsync<JsonElement>("api/my-subscriptions");
        Assert.AreEqual("past_due", mine.GetProperty("subscriptions")[0].GetProperty("state").GetString());
        _stub.WrongOwner = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        await Login("admin@microsoft.com");
        var other = await _client.GetFromJsonAsync<JsonElement>("api/my-subscriptions");
        Assert.AreEqual(0, other.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(1, _stub.Customers);
        Assert.AreEqual(1, _stub.Subscriptions);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ConcurrentClaimStopsSecondWrite(bool customer)
    {
        await Login();
        _stub.BlockCustomer = customer;
        _stub.BlockSubscription = !customer;
        var first = Subscribe();
        await _stub.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try { Assert.AreEqual(HttpStatusCode.Accepted, (await Subscribe()).StatusCode); }
        finally { _stub.Resume.TrySetResult(); }
        Assert.AreEqual(HttpStatusCode.OK, (await first).StatusCode);
        Assert.AreEqual(1, _stub.Customers);
        Assert.AreEqual(1, _stub.Subscriptions);
    }

    [TestMethod]
    public async Task LostCustomerAndSubscriptionResponsesAreReconciled()
    {
        await Login();
        _stub.DropCustomerResponse = _stub.DropSubscriptionResponse = true;
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _stub.Customers);
        Assert.AreEqual(1, _stub.Subscriptions);
    }

    [TestMethod]
    public async Task UnreadableLookupCannotTriggerWriteAndUnreadableSuccessIsReconciled()
    {
        await Login();
        _stub.CorruptCustomerLookup = true;
        var problem = await Subscribe();
        Assert.AreEqual(HttpStatusCode.BadGateway, problem.StatusCode);
        Assert.IsFalse((await problem.Content.ReadAsStringAsync()).Contains("MaxioAdvancedBilling"));
        Assert.AreEqual(0, _stub.Customers);
        _stub.CorruptCustomerLookup = false;
        _stub.CorruptSubscriptionReply = true;
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _stub.Subscriptions);
    }

    [TestMethod]
    public async Task TransientProviderErrorDoesNotResendWrite()
    {
        await Login();
        _stub.RejectSubscription = HttpStatusCode.ServiceUnavailable;
        Assert.AreEqual(HttpStatusCode.Accepted, (await Subscribe()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Accepted, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _stub.Subscriptions);
    }

    [TestMethod]
    public async Task SweepCompletesInvisibleWriteWithoutResending()
    {
        await Login();
        _stub.DropSubscriptionResponse = _stub.HideSubscription = true;
        Assert.AreEqual(HttpStatusCode.Accepted, (await Subscribe()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Accepted, (await Subscribe()).StatusCode);
        _stub.HideSubscription = false;
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var unresolved = await db.BillingClaims.SingleAsync(c => c.ProviderId == null);
        unresolved.CheckAfter = DateTimeOffset.UtcNow.AddSeconds(-1);
        await db.SaveChangesAsync();
        await scope.ServiceProvider.GetRequiredService<SubscriptionService>().ReconcileAsync(CancellationToken.None);
        await db.Entry(unresolved).ReloadAsync();
        Assert.AreEqual(71, unresolved.ProviderId);
        Assert.AreEqual(1, _stub.Subscriptions);
    }

    [TestMethod]
    public async Task LookupFailureDoesNotAuthorizeCreateAndRejectionReleasesClaim()
    {
        await Login();
        _stub.CustomerLookupError = HttpStatusCode.Unauthorized;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await Subscribe()).StatusCode);
        Assert.AreEqual(0, _stub.Customers);
        _stub.CustomerLookupError = null;
        _stub.RejectSubscription = HttpStatusCode.UnprocessableEntity;
        var rejected = await Subscribe();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.IsFalse((await rejected.Content.ReadAsStringAsync()).Contains("private provider detail"));
        _stub.RejectSubscription = null;
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _stub.Customers);
        Assert.AreEqual(2, _stub.Subscriptions);
    }
}
