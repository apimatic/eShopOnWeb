using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using MaxioAdvancedBilling;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly BillingStub _billing = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void SetUp()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            var database = Guid.NewGuid().ToString();
            services.AddScoped(_ => new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(database).Options);
            services.AddHttpClient(nameof(MaxioAdvancedBillingClient)).ConfigurePrimaryHttpMessageHandler(() => _billing);
        }));
        _client = _app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
    }

    [TestCleanup]
    public void CleanUp()
    {
        _client?.Dispose();
        _app.Dispose();
    }

    private Task<HttpResponseMessage> Subscribe(string productHandle = "monthly") =>
        _client.PostAsJsonAsync("api/subscriptions", new { productHandle, customerId = 999, email = "ignored@example.invalid" });

    [TestMethod]
    public void MissingConfigurationFailsStartup()
    {
        var services = new ServiceCollection();
        services.AddMaxioBilling(new ConfigurationBuilder().Build());
        using var provider = services.BuildServiceProvider();
        var validation = provider.GetRequiredService<IStartupValidator>();
        var error = Assert.ThrowsException<OptionsValidationException>(validation.Validate);
        StringAssert.Contains(error.Message, "Maxio:ApiKey");
        StringAssert.Contains(error.Message, "Maxio:Subdomain");
        StringAssert.Contains(error.Message, "Maxio:ProductFamilyHandle");
    }

    [TestMethod]
    public async Task MalformedSignupBodiesRespectStatusAndNeverLeak()
    {
        _billing.MalformedSignup = 422;
        var refused = await Subscribe();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.IsFalse((await refused.Content.ReadAsStringAsync()).Contains("private"));
        _billing.MalformedSignup = 201;
        var recovered = await Subscribe();
        Assert.AreEqual(HttpStatusCode.OK, recovered.StatusCode);
        Assert.AreEqual(42, (await recovered.Content.ReadFromJsonAsync<Enrollment>())!.Subscription!.Id);
        Assert.AreEqual(2, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task AnonymousRequestsNeverReachBilling()
    {
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe()).StatusCode);
        Assert.AreEqual(0, _billing.Requests);
    }

    [TestMethod]
    public async Task OnlyEligibleFamilyProductsCanBePurchased()
    {
        var catalog = await _client.GetFromJsonAsync<SubscriptionPlans>("api/subscription-plans");
        Assert.AreEqual("monthly", catalog!.Plans.Single().ProductHandle);
        Assert.IsFalse(catalog.IsTruncated);
        foreach (var handle in new[] { "other", "retired", "card", "unknown-unit", "", "missing" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await Subscribe(handle)).StatusCode);
        _billing.RepeatPage = true;
        Assert.IsTrue((await _client.GetFromJsonAsync<SubscriptionPlans>("api/subscription-plans"))!.IsTruncated);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await Subscribe()).StatusCode);
        Assert.AreEqual(0, _billing.CustomerWrites);
        Assert.AreEqual(0, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConcurrentClicksAndReplayUseOneCustomerAndEnrollment()
    {
        _billing.BlockCustomer = true;
        _billing.BlockSubscription = true;
        var first = Subscribe();
        await _billing.CustomerStarted.Task.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.AreEqual(HttpStatusCode.Accepted, (await Subscribe()).StatusCode);
        _billing.AllowCustomer.SetResult();
        await _billing.SubscriptionStarted.Task.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.AreEqual(HttpStatusCode.Accepted, (await Subscribe()).StatusCode);
        _billing.AllowSubscription.SetResult();
        var created = await first;
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var result = (await created.Content.ReadFromJsonAsync<Enrollment>())!.Subscription!;
        Assert.AreEqual(6500L, result.Plan.PriceInCents);
        Assert.AreEqual("active", result.State);
        Assert.IsNotNull(result.NextBillingDate);
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
        Assert.IsTrue(_billing.ValidPayload);
        _billing.State = "future_state";
        var mine = await _client.GetFromJsonAsync<MySubscriptions>("api/my-subscriptions");
        Assert.AreEqual("future_state", mine!.Subscriptions.Single().State);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<MySubscriptions>("api/my-subscriptions"))!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task LostCustomerAndSubscriptionResponsesReconcileWithoutResend()
    {
        _billing.DropCustomerResponse = true;
        _billing.DropSubscriptionResponse = true;
        var result = await (await Subscribe()).Content.ReadFromJsonAsync<Enrollment>();
        Assert.AreEqual(42, result!.Subscription!.Id);
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task DelayedVisibilityStaysPendingUntilSweep()
    {
        _billing.DropSubscriptionResponse = true;
        _billing.HideSubscription = true;
        Assert.AreEqual(HttpStatusCode.Accepted, (await Subscribe()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Accepted, (await Subscribe()).StatusCode);
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var pending = await db.BillingClaims.SingleAsync(c => c.ProviderId == null);
        pending.CheckedAt = DateTimeOffset.UtcNow.AddMinutes(-2);
        await db.SaveChangesAsync();
        _billing.HideSubscription = false;
        await scope.ServiceProvider.GetRequiredService<IBillingRecovery>().RecoverAsync(default);
        await db.Entry(pending).ReloadAsync();
        Assert.AreEqual(42, pending.ProviderId);
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task RefusalReleasesOnlyEnrollmentClaim()
    {
        _billing.Reject = true;
        var rejected = await Subscribe();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.IsFalse((await rejected.Content.ReadAsStringAsync()).Contains("private"));
        _billing.Reject = false;
        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(2, _billing.SubscriptionWrites);
        _billing.ForeignOwner = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
    }

    [DataTestMethod]
    [DataRow(401, 503)]
    [DataRow(403, 503)]
    [DataRow(429, 503)]
    [DataRow(200, 502)]
    public async Task LookupFailureIsNotAbsence(int upstream, int expected)
    {
        _billing.LookupError = upstream;
        var response = await Subscribe();
        Assert.AreEqual(expected, (int)response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private"));
        Assert.AreEqual(0, _billing.CustomerWrites);
    }

    private sealed class BillingStub : HttpMessageHandler
    {
        public bool DropCustomerResponse, DropSubscriptionResponse, HideSubscription, BlockCustomer, BlockSubscription,
            ForeignOwner, Reject, RepeatPage, ValidPayload;
        public int Requests, CustomerWrites, SubscriptionWrites, LookupError, MalformedSignup;
        public string State = "active";
        public readonly TaskCompletionSource CustomerStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource SubscriptionStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource AllowCustomer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource AllowSubscription = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string? _customer, _subscription;

        private static object Plan(string handle, string family = "test-family", bool card = false,
            string? archived = null, string unit = "month") => new
        {
            handle, name = "Plan", price_in_cents = 6500, interval = 1, interval_unit = unit,
            product_family = new { handle = family }, require_credit_card = card, archived_at = archived
        };
        private object Customer => new { id = 7, reference = _customer };
        private object Subscription => new
        {
            subscription = new { id = 42, reference = _subscription, product = Plan("monthly"),
                customer = ForeignOwner ? new { id = 8, reference = _customer } : Customer,
                currency = "USD", state = State, next_assessment_at = "2030-01-02T00:00:00Z" }
        };
        private static HttpResponseMessage Json(object body, int status = 200) => new((HttpStatusCode)status)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            var uri = message.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic", message.Headers.Authorization?.Scheme);
            var query = HttpUtility.ParseQueryString(uri.Query);
            var body = message.Content == null ? default : JsonSerializer.Deserialize<JsonElement>(await message.Content.ReadAsStringAsync(ct));
            switch (uri.AbsolutePath)
            {
                case "/test/products.json":
                    if (query["page"] == "1") return Json(new[] { new { product = Plan("other", "different") } });
                    if (query["page"] != "2" && !RepeatPage) return Json(Array.Empty<object>());
                    return Json(new[] { new { product = Plan("monthly") }, new { product = Plan("card", card: true) },
                        new { product = Plan("retired", archived: "2020-01-01T00:00:00Z") }, new { product = Plan("unknown-unit", unit: "future") } });
                case "/test/customers/lookup.json":
                    if (LookupError != 0) return Json(new { customer = "private" }, LookupError);
                    return _customer != null && _customer == query["reference"] ? Json(new { customer = Customer }) : Json(new { }, 404);
                case "/test/customers.json":
                    Interlocked.Increment(ref CustomerWrites);
                    CustomerStarted.TrySetResult();
                    if (BlockCustomer) await AllowCustomer.Task.WaitAsync(ct);
                    var customer = body.GetProperty("customer");
                    _customer = customer.GetProperty("reference").GetString();
                    ValidPayload = customer.GetProperty("email").GetString() == "demouser@microsoft.com";
                    if (DropCustomerResponse) throw new HttpRequestException("lost response");
                    return Json(new { customer = Customer }, 201);
                case "/test/customers/7/subscriptions.json":
                    return Json(_subscription == null || HideSubscription ? Array.Empty<object>() : new[] { Subscription });
                case "/test/subscriptions/lookup.json":
                    return _subscription == null || HideSubscription || query["reference"] != _subscription ? Json(new { }, 404) : Json(Subscription);
                case "/test/subscriptions.json":
                    Interlocked.Increment(ref SubscriptionWrites);
                    SubscriptionStarted.TrySetResult();
                    if (BlockSubscription) await AllowSubscription.Task.WaitAsync(ct);
                    if (Reject) return Json(new { errors = new[] { "private" } }, 422);
                    if (MalformedSignup == 422) return Json(new { errors = "private" }, 422);
                    var subscription = body.GetProperty("subscription");
                    ValidPayload &= subscription.GetProperty("customer_id").GetInt32() == 7 &&
                        subscription.GetProperty("product_handle").GetString() == "monthly" &&
                        subscription.GetProperty("payment_collection_method").GetString() == "remittance";
                    _subscription = subscription.GetProperty("reference").GetString();
                    if (DropSubscriptionResponse) throw new HttpRequestException("lost response");
                    if (MalformedSignup == 201) return Json(new { subscription = "private" }, 201);
                    return Json(Subscription, 201);
                default: throw new InvalidOperationException("Unexpected billing request");
            }
        }
    }
}
