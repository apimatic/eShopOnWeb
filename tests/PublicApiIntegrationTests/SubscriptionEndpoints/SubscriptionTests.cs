using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private readonly BillingStub _stub = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;
    private const string Plans = "/api/subscription-plans", Mine = "/api/my-subscriptions", Subscribe = "/api/subscriptions";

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
        _client = _app.CreateClient(new() { BaseAddress = new Uri("https://localhost"), HandleCookies = false });
    }

    [TestCleanup]
    public void DisposeHost()
    {
        _client.Dispose();
        _app.Dispose();
    }

    private async Task Login(string username = "demouser@microsoft.com")
    {
        var response = await _client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var auth = await response.Content.ReadFromJsonAsync<JsonElement>();
        _client.DefaultRequestHeaders.Authorization = new("Bearer", auth.GetProperty("token").GetString());
    }

    private Task<HttpResponseMessage> Enroll(string productHandle = "gold") => _client.PostAsJsonAsync(Subscribe, new { productHandle });

    [TestMethod]
    public async Task RequiresJwtAndRejectsSpoofedIdentity()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Enroll()).StatusCode);
        await Login();
        var spoof = await _client.PostAsJsonAsync(Subscribe, new { productHandle = "gold", customerId = 77 });
        Assert.AreEqual(HttpStatusCode.BadRequest, spoof.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Enroll(" ")).StatusCode);
        Assert.IsTrue(_stub.Calls.IsEmpty);
    }

    [TestMethod]
    public async Task OnlyOffersEligiblePlansAcrossPagesAndValidatesBeforeWrites()
    {
        await Login();
        _stub.FullPages = true;
        var catalog = await _client.GetFromJsonAsync<JsonElement>(Plans);
        var plans = catalog.GetProperty("plans");
        Assert.AreEqual(2, plans.GetArrayLength());
        Assert.AreEqual(3210, plans[0].GetProperty("priceInCents").GetInt32());
        foreach (var handle in new[] { "old", "other", "GOLD", "missing" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await Enroll(handle)).StatusCode);
        Assert.AreEqual(0, _stub.CustomerWrites);
        Assert.AreEqual(HttpStatusCode.OK, (await Enroll()).StatusCode);
    }

    [TestMethod]
    public async Task RejectsTruncatedCatalogAndUnreadableLookups()
    {
        await Login();
        _stub.UnendingPages = true;
        var response = await Enroll();
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "subscription_catalog_incomplete");
        Assert.AreEqual(50, _stub.Calls.Count);
        _stub.UnendingPages = false;
        _stub.BrokenLookup = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await Enroll()).StatusCode);
        Assert.AreEqual(0, _stub.CustomerWrites);
        _stub.ProductError = HttpStatusCode.Unauthorized;
        response = await _client.GetAsync(Plans);
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private diagnostic"));
    }

    [TestMethod]
    public async Task ConcurrentClicksReuseCustomerAndEnrollmentAndReadFreshAccountState()
    {
        await Login();
        var results = await Task.WhenAll(Enroll(), Enroll(), Enroll("silver"));
        foreach (var result in results) Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
        Assert.AreEqual(1, _stub.CustomerWrites);
        Assert.AreEqual(2, _stub.SubscriptionWrites);
        var body = JsonDocument.Parse(_stub.Calls.Single(c => c.Path == "/customers.json").Body!).RootElement.GetProperty("customer");
        Assert.AreEqual("demouser@microsoft.com", body.GetProperty("email").GetString());
        Assert.IsFalse(string.IsNullOrEmpty(body.GetProperty("first_name").GetString()));
        Assert.IsFalse(string.IsNullOrEmpty(body.GetProperty("last_name").GetString()));
        var sub = JsonDocument.Parse(_stub.Calls.First(c => c.Path == "/subscriptions.json").Body!).RootElement.GetProperty("subscription");
        Assert.AreEqual(734, sub.GetProperty("customer_id").GetInt32());
        Assert.AreEqual("remittance", sub.GetProperty("payment_collection_method").GetString());
        CollectionAssert.AreEquivalent(new[] { "reference", "customer_id", "product_handle", "payment_collection_method",
            "defer_signup", "dunning_communication_delay_enabled" }, sub.EnumerateObject().Select(p => p.Name).ToArray());
        _stub.State = "future_state";
        var mine = (await _client.GetFromJsonAsync<JsonElement>(Mine)).GetProperty("subscriptions");
        Assert.AreEqual(2, mine.GetArrayLength());
        Assert.AreEqual("future_state", mine[0].GetProperty("state").GetString());
        Assert.AreEqual(2999, mine[0].GetProperty("priceInCents").GetInt32());
        Assert.AreEqual("EUR", mine[0].GetProperty("currency").GetString());
        Assert.AreEqual("2030-02-01T05:00:00+02:00", mine[0].GetProperty("nextBillingDate").GetString());
        await Login("admin@microsoft.com");
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<JsonElement>(Mine)).GetProperty("subscriptions").GetArrayLength());
    }

    [TestMethod]
    [DataRow("/customers.json")]
    [DataRow("/subscriptions.json")]
    public async Task LostCreateResponseReconcilesByReferenceWithoutResending(string path)
    {
        await Login();
        _stub.DropAfterCommit = path;
        var response = await Enroll();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var links = await db.BillingClaims.ToListAsync();
        CollectionAssert.AreEquivalent(new int?[] { 734, 93 }, links.Select(c => c.ProviderId).ToArray());
        Assert.AreEqual(HttpStatusCode.OK, (await Enroll()).StatusCode);
        db.RemoveRange(links);
        await db.SaveChangesAsync();
        Assert.AreEqual(HttpStatusCode.OK, (await Enroll()).StatusCode);
        Assert.AreEqual(1, _stub.CustomerWrites);
        Assert.AreEqual(1, _stub.SubscriptionWrites);
    }

    [TestMethod]
    public async Task RefusalReleasesOnlyEnrollmentAndUnknownDeliveryStaysPending()
    {
        await Login();
        _stub.RejectEnrollment = true;
        var refused = await Enroll();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.IsFalse((await refused.Content.ReadAsStringAsync()).Contains("private diagnostic"));
        _stub.RejectEnrollment = false;
        _stub.DropAfterCommit = "/subscriptions.json";
        _stub.HideEnrollment = true;
        Assert.AreEqual(HttpStatusCode.Accepted, (await Enroll()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Accepted, (await _client.GetAsync(Mine)).StatusCode);
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var pending = await db.BillingClaims.SingleAsync(c => c.ProviderId == null);
        pending.CheckedAt = DateTime.UtcNow.AddMinutes(-2);
        await db.SaveChangesAsync();
        _stub.HideEnrollment = false;
        Assert.AreEqual(HttpStatusCode.OK, (await Enroll()).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await _client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(1, _stub.CustomerWrites);
        Assert.AreEqual(2, _stub.SubscriptionWrites);
    }
}
