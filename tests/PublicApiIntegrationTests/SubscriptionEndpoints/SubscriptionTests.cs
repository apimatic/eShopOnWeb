using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private readonly BillingStub _stub = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;
    private const string Plans = "/api/subscription-plans";
    private const string Account = "/api/my-subscriptions";

    [TestInitialize]
    public void Setup()
    {
        var database = Guid.NewGuid().ToString();
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host.ConfigureServices(services =>
        {
            services.AddScoped(_ => new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(database + "-identity").Options);
            services.AddScoped(_ => new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(database).Options);
            services.AddHttpClient(BillingRegistration.ClientName).ConfigurePrimaryHttpMessageHandler(() => _stub);
        }));
        _client = _app.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client?.Dispose();
        _app?.Dispose();
    }

    private async Task Login(string username = "demouser@microsoft.com")
    {
        var result = await _client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var auth = await result.Content.ReadFromJsonAsync<JsonElement>();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.GetProperty("token").GetString());
    }

    private Task<HttpResponseMessage> Subscribe(string productHandle = "gold") =>
        _client.PostAsJsonAsync("/api/subscriptions", new { productHandle });

    [TestMethod]
    public async Task TokenRequiredEvenWithCookieAndNoIdentityOverrides()
    {
        await Login();
        var bearer = _client.DefaultRequestHeaders.Authorization;
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Account)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe()).StatusCode);
        _client.DefaultRequestHeaders.Authorization = bearer;
        var forged = await _client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "gold", customerId = 65 });
        Assert.AreEqual(HttpStatusCode.BadRequest, forged.StatusCode);
        Assert.IsTrue(_stub.Requests.IsEmpty);
    }

    [TestMethod]
    public async Task OnlyOffersFromCompleteConfiguredFamilyScanCanBePurchased()
    {
        await Login();
        var result = await _client.GetFromJsonAsync<PlanList>(Plans);
        Assert.AreEqual("gold", result!.Plans.Single().ProductHandle);
        Assert.IsFalse(result.IsPartial);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Subscribe("hidden")).StatusCode);
        _stub.RepeatPage = true;
        Assert.IsTrue((await _client.GetFromJsonAsync<PlanList>(Plans))!.IsPartial);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await Subscribe()).StatusCode);
        _stub.MalformedProduct = true;
        var error = await Subscribe();
        Assert.AreEqual(HttpStatusCode.BadGateway, error.StatusCode);
        Assert.IsFalse((await error.Content.ReadAsStringAsync()).Contains("private details"));
        Assert.AreEqual(0, _stub.Customers);
    }

    [TestMethod]
    public async Task ConcurrentAndSequentialPostsShareOneSignupAndReadLiveState()
    {
        await Login();
        var responses = await Task.WhenAll(Subscribe(), Subscribe());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, responses.Select(r => r.StatusCode).ToArray());
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _stub.Customers);
        Assert.AreEqual(1, _stub.Subscriptions);
        Assert.AreEqual("demouser@microsoft.com", _stub.CustomerBody.GetProperty("email").GetString());
        Assert.AreEqual(83, _stub.SubscriptionBody.GetProperty("customer_id").GetInt32());
        Assert.AreEqual("gold", _stub.SubscriptionBody.GetProperty("product_handle").GetString());
        Assert.AreEqual("remittance", _stub.SubscriptionBody.GetProperty("payment_collection_method").GetString());
        _stub.State = "future_state";
        var current = (await _client.GetFromJsonAsync<SubscriptionList>(Account))!.Subscriptions.Single();
        Assert.AreEqual(4400L, current.PriceInCents);
        Assert.AreEqual("CAD", current.Currency);
        Assert.AreEqual("future_state", current.State);
        Assert.AreEqual(2030, current.NextBillingDate!.Value.Year);
        _stub.WrongOwner = true;
        Assert.AreEqual(HttpStatusCode.Conflict, (await _client.GetAsync(Account)).StatusCode);
        await Login("admin@microsoft.com");
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<SubscriptionList>(Account))!.Subscriptions.Count);
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task DroppedResponseReconcilesWithoutResending(bool customer, bool subscription)
    {
        await Login();
        _stub.DropCustomer = customer;
        _stub.DropSubscription = subscription;
        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe()).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _stub.Customers);
        Assert.AreEqual(1, _stub.Subscriptions);
    }

    [TestMethod]
    public async Task RecoverySettlesDelayedVisibilityWithoutAnotherWrite()
    {
        await Login();
        _stub.DropSubscription = _stub.Invisible = true;
        Assert.AreEqual(HttpStatusCode.Accepted, (await Subscribe()).StatusCode);
        Assert.IsTrue((await _client.GetFromJsonAsync<SubscriptionList>(Account))!.Pending);
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var pending = await db.BillingClaims.SingleAsync(c => c.ProviderId == null);
        pending.CheckAfter = DateTimeOffset.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();
        _stub.Invisible = false;
        await scope.ServiceProvider.GetRequiredService<IBillingRecovery>().SweepAsync(default);
        Assert.IsFalse((await _client.GetFromJsonAsync<SubscriptionList>(Account))!.Pending);
        Assert.AreEqual(1, _stub.Subscriptions);
    }

    [TestMethod]
    public async Task MalformedRefusalRemainsPendingWithoutAutomaticRetry()
    {
        await Login();
        _stub.MalformedRefusal = true;
        Assert.AreEqual(HttpStatusCode.Accepted, (await Subscribe()).StatusCode);
        Assert.IsTrue((await _client.GetFromJsonAsync<SubscriptionList>(Account))!.Pending);
        Assert.AreEqual(1, _stub.Subscriptions);
    }

    [TestMethod]
    public async Task MalformedSuccessUsesProviderReadBack()
    {
        await Login();
        _stub.MalformedSuccess = true;
        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _stub.Subscriptions);
        Assert.AreEqual(98, (await _client.GetFromJsonAsync<SubscriptionList>(Account))!.Subscriptions.Single().SubscriptionId);
    }

    [TestMethod]
    public async Task ConfirmedRefusalReleasesOnlyEnrollmentClaim()
    {
        await Login();
        _stub.Reject = true;
        var declined = await Subscribe();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, declined.StatusCode);
        Assert.IsFalse((await declined.Content.ReadAsStringAsync()).Contains("private details"));
        _stub.Reject = false;
        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _stub.Customers);
        Assert.AreEqual(2, _stub.Subscriptions);
    }
}
