using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private const string Subscribe = "/api/subscriptions";
    private const string Plans = "/api/subscription-plans";
    private const string Account = "/api/my-subscriptions";
    private static readonly object Signup = new { productHandle = "annual", firstName = "Demo", lastName = "Shopper" };
    private readonly BillingHandler _billing = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Setup()
    {
        var database = Guid.NewGuid().ToString();
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.Remove(services.Single(s => s.ServiceType == typeof(DbContextOptions<CatalogContext>)));
            services.AddDbContext<CatalogContext>(o => o.UseInMemoryDatabase(database));
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => _billing);
        }));
        _client = _app.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
    }

    [TestCleanup]
    public void Cleanup() => _app.Dispose();

    private async Task Login(string username = "demouser@microsoft.com")
    {
        var auth = await _client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var body = await auth.Content.ReadFromJsonAsync<JsonElement>();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", body.GetProperty("token").GetString());
    }

    [TestMethod]
    public async Task RequiresBearerAndOnlyOffersConfiguredCardlessPlans()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Account)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.PostAsJsonAsync(Subscribe, Signup)).StatusCode);
        await Login();
        var catalog = await _client.GetFromJsonAsync<PlanCatalog>(Plans);
        Assert.AreEqual("annual", catalog!.Plans.Single().ProductHandle);
        Assert.AreEqual(999L, catalog.Plans.Single().PriceInCents);
        foreach (var handle in new[] { "", "foreign", "archived", "card", "ANNUAL" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync(Subscribe, new { productHandle = handle })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync(Subscribe, new { productHandle = "annual", customerId = 44 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync(Subscribe, new { productHandle = "annual" })).StatusCode);
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<SubscriptionAccount>(Account))!.Subscriptions.Count);
        Assert.AreEqual(0, _billing.CustomerWrites + _billing.Enrollments);
    }

    [TestMethod]
    public async Task ConcurrentSignupAndReplayUseOneCustomerAndOneSubscription()
    {
        await Login();
        _billing.Race = true;
        var responses = await Task.WhenAll(_client.PostAsJsonAsync(Subscribe, Signup), _client.PostAsJsonAsync(Subscribe, Signup));
        Assert.IsTrue(responses.All(r => r.IsSuccessStatusCode));
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        var replay = await _client.PostAsJsonAsync(Subscribe, new { productHandle = "annual" });
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        var details = await replay.Content.ReadFromJsonAsync<SubscriptionDetails>();
        Assert.AreEqual(888L, details!.PriceInCents);
        Assert.AreEqual("active", details.State);
        Assert.IsNotNull(details.NextBillingAt);
        _billing.State = "future_state";
        var account = await _client.GetFromJsonAsync<SubscriptionAccount>(Account);
        Assert.AreEqual(details.SubscriptionId, account!.Subscriptions.Single().SubscriptionId);
        Assert.AreEqual("future_state", account.Subscriptions.Single().State);
        await Login("admin@microsoft.com");
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<SubscriptionAccount>(Account))!.Subscriptions.Count);
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.Enrollments);
    }

    [DataTestMethod]
    [DataRow("customer")]
    [DataRow("subscription")]
    public async Task RecoversCommittedWriteAfterConnectionLoss(string drop)
    {
        await Login();
        _billing.Drop = drop;
        var response = await _client.PostAsJsonAsync(Subscribe, Signup);
        Assert.IsTrue(response.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK);
        Assert.AreEqual(73, (await response.Content.ReadFromJsonAsync<SubscriptionDetails>())!.SubscriptionId);
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.Enrollments);
    }

    [TestMethod]
    public async Task WorkerSettlesDelayedEnrollmentWithoutReposting()
    {
        await Login();
        _billing.Drop = "subscription";
        _billing.Hidden = true;
        Assert.AreEqual(HttpStatusCode.Accepted, (await _client.PostAsJsonAsync(Subscribe, Signup)).StatusCode);
        Assert.IsTrue((await _client.GetFromJsonAsync<SubscriptionAccount>(Account))!.Pending);
        Assert.AreEqual(HttpStatusCode.Accepted, (await _client.PostAsJsonAsync(Subscribe, Signup)).StatusCode);
        _billing.Hidden = false;
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        (await db.BillingClaims.SingleAsync(c => c.ProviderId == null)).CheckAfterUtc = DateTime.UtcNow.AddSeconds(-1);
        await db.SaveChangesAsync();
        Assert.IsTrue(await scope.ServiceProvider.GetRequiredService<IBillingRecovery>().CheckNextAsync(default));
        var account = await _client.GetFromJsonAsync<SubscriptionAccount>(Account);
        Assert.IsFalse(account!.Pending);
        Assert.AreEqual(73, account.Subscriptions.Single().SubscriptionId);
        Assert.AreEqual(1, _billing.Enrollments);
    }

    [TestMethod]
    public async Task RefusalReleasesOnlyEnrollmentAndDoesNotExposeProviderErrors()
    {
        await Login();
        _billing.Reject = true;
        var refused = await _client.PostAsJsonAsync(Subscribe, Signup);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.IsFalse((await refused.Content.ReadAsStringAsync()).Contains("private"));
        _billing.Reject = false;
        Assert.AreEqual(HttpStatusCode.Created, (await _client.PostAsJsonAsync(Subscribe, Signup)).StatusCode);
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(2, _billing.Enrollments);
    }

    [TestMethod]
    public async Task FailedSignupIsVisibleButNeverConfirmedAsAnEnrollment()
    {
        await Login();
        _billing.State = "failed_to_create";
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await _client.PostAsJsonAsync(Subscribe, Signup)).StatusCode);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await _client.PostAsJsonAsync(Subscribe, Signup)).StatusCode);
        var account = await _client.GetFromJsonAsync<SubscriptionAccount>(Account);
        Assert.AreEqual("failed_to_create", account!.Subscriptions.Single().State);
        Assert.AreEqual(1, _billing.Enrollments);
    }

    [TestMethod]
    public async Task UnreadableLookupNeverTriggersCreate()
    {
        await Login();
        _billing.Malformed = true;
        var response = await _client.PostAsJsonAsync(Subscribe, Signup);
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("Maxio"));
        Assert.AreEqual(0, _billing.CustomerWrites);
    }

    [TestMethod]
    public async Task PaginatesBeforeFilteringAndFailsClosedOnNoProgress()
    {
        await Login();
        _billing.Paged = true;
        var catalog = await _client.GetFromJsonAsync<PlanCatalog>(Plans);
        Assert.IsFalse(catalog!.IsTruncated);
        Assert.AreEqual("annual", catalog.Plans.Single().ProductHandle);
        _billing.Repeat = true;
        Assert.IsTrue((await _client.GetFromJsonAsync<PlanCatalog>(Plans))!.IsTruncated);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await _client.PostAsJsonAsync(Subscribe, Signup)).StatusCode);
        Assert.AreEqual(0, _billing.CustomerWrites);
    }

    [TestMethod]
    public void RequiresSecretBeforeStartup()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        Assert.ThrowsException<InvalidOperationException>(() => new ServiceCollection().AddMaxioBilling(config));
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public int CustomerWrites, Enrollments;
        public bool Hidden, Reject, Malformed, Race, Paged, Repeat;
        public string? Drop;
        public string State = "active";
        private string? _customer, _subscription;
        private readonly TaskCompletionSource _bothLooking = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _lookups;
        private object Customer => new { id = 51, reference = _customer };
        private object Subscription => new
        {
            subscription = new
            {
                id = 73, reference = _subscription, customer = Customer, product = Product(), state = State,
                currency = "EUR", product_price_in_cents = 888, next_assessment_at = "2031-03-15T10:00:00Z"
            }
        };

        private static object Product(string handle = "annual", string family = "test-family", bool card = false, string? archived = null) =>
            new { handle, name = "Annual", product_family = new { handle = family }, price_in_cents = 999,
                interval = 12, interval_unit = "month", require_credit_card = card, archived_at = archived };

        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(value) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization!.Scheme);
            var body = request.Content == null ? default : await request.Content.ReadFromJsonAsync<JsonElement>(ct);
            switch (request.Method.Method, uri.AbsolutePath)
            {
                case ("GET", "/test/products.json"):
                    if (Paged && (Repeat || uri.Query.Contains("page=1&")))
                        return Json(Enumerable.Range(1, 200).Select(i => new { product = Product("item" + i, "other") }));
                    return Json(new[] { Product(), Product("foreign", "other"), Product("card", card: true),
                        Product("archived", archived: "2020-01-01T10:00:00Z") }.Select(p => new { product = p }));
                case ("GET", "/test/customers/lookup.json"):
                    if (Malformed) return Json(new { });
                    if (Race && _customer == null)
                    {
                        if (Interlocked.Increment(ref _lookups) == 2) _bothLooking.TrySetResult();
                        await _bothLooking.Task.WaitAsync(TimeSpan.FromSeconds(3), ct);
                        return new(HttpStatusCode.NotFound);
                    }
                    return _customer != null && uri.Query.Contains(_customer) ? Json(new { customer = Customer }) : new(HttpStatusCode.NotFound);
                case ("POST", "/test/customers.json"):
                    Interlocked.Increment(ref CustomerWrites);
                    var customer = body.GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    _customer = customer.GetProperty("reference").GetString();
                    if (Drop == "customer") throw new HttpRequestException("reset");
                    return Json(new { customer = Customer });
                case ("GET", "/test/customers/51/subscriptions.json"):
                    return Json(_subscription == null || Hidden ? Array.Empty<object>() : new[] { Subscription });
                case ("GET", "/test/subscriptions/lookup.json"):
                    return _subscription != null && !Hidden && uri.Query.Contains(_subscription) ? Json(Subscription) : new(HttpStatusCode.NotFound);
                case ("POST", "/test/subscriptions.json"):
                    Interlocked.Increment(ref Enrollments);
                    var sub = body.GetProperty("subscription");
                    Assert.AreEqual(51, sub.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("annual", sub.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", sub.GetProperty("payment_collection_method").GetString());
                    Assert.IsFalse(sub.TryGetProperty("customer_attributes", out _));
                    if (Reject) return Json(new { errors = new[] { "private diagnostic" } }, HttpStatusCode.UnprocessableEntity);
                    _subscription = sub.GetProperty("reference").GetString();
                    if (Drop == "subscription") throw new HttpRequestException("reset");
                    return Json(Subscription);
                default: throw new AssertFailedException("Unexpected billing operation");
            }
        }
    }
}
