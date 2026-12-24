using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SubscriptionResponse = Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.SubscriptionResponse;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private const string Plans = "/api/subscription-plans", Subscribe = "/api/subscriptions", Mine = "/api/my-subscriptions";
    private static readonly object Selection = new { productHandle = "annual" };
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Clock _clock = new();
    private readonly BillingHandler _billing = new();
    private WebApplicationFactory<Program> _host = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Start()
    {
        var database = Guid.NewGuid().ToString();
        _host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddSingleton<TimeProvider>(_clock);
            services.AddScoped(_ => new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(database).Options);
            services.AddHttpClient(nameof(MaxioAdvancedBillingClient)).ConfigurePrimaryHttpMessageHandler(() => _billing);
        }));
        _client = _host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        _client.DefaultRequestHeaders.Authorization = new("Bearer", ApiTokenHelper.GetNormalUserToken());
    }

    [TestCleanup]
    public void Stop()
    {
        _client?.Dispose();
        _host?.Dispose();
        if (_billing.Failure != null) throw _billing.Failure;
    }

    [TestMethod]
    public async Task RequiresBearerForEveryRoute()
    {
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.PostAsJsonAsync(Subscribe, Selection)).StatusCode);
        Assert.AreEqual(0, _billing.Calls);
    }

    [TestMethod]
    public async Task FiltersCatalogBeforeAnyWriteAndRejectsInjectedIdentity()
    {
        _billing.FullFirstPage = true;
        var catalog = await _client.GetFromJsonAsync<PlanCatalog>(Plans);
        Assert.AreEqual("annual", catalog!.Plans.Single().Handle);
        Assert.IsFalse(catalog.IsTruncated);
        Assert.AreEqual(2, _billing.Calls);
        foreach (var handle in new[] { "foreign", "retired", "card", "ANNUAL" })
            Assert.AreEqual(422, (int)(await _client.PostAsJsonAsync(Subscribe, new { productHandle = handle })).StatusCode);
        Assert.AreEqual(400, (int)(await _client.PostAsJsonAsync(Subscribe, new { productHandle = " " })).StatusCode);
        Assert.AreEqual(400, (int)(await _client.PostAsJsonAsync(Subscribe, new { productHandle = "annual", customerId = 17 })).StatusCode);
        Assert.AreEqual(0, _billing.Customers);
    }

    [TestMethod]
    public async Task IncompleteCatalogNeverAuthorizesEnrollment()
    {
        _billing.RepeatPage = true;
        Assert.IsTrue((await _client.GetFromJsonAsync<PlanCatalog>(Plans))!.IsTruncated);
        Assert.AreEqual(503, (int)(await _client.PostAsJsonAsync(Subscribe, Selection)).StatusCode);
        Assert.AreEqual(0, _billing.Customers);
    }

    [TestMethod]
    public async Task ConcurrentClicksClaimEachWriteBeforeDispatchAndReadFreshAccountData()
    {
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<MySubscriptionsResponse>(Mine))!.Subscriptions.Count);
        Assert.AreEqual(0, _billing.Customers);
        _billing.PauseWrites = true;
        var first = _client.PostAsJsonAsync(Subscribe, Selection);
        await _billing.CreatingCustomer.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(HttpStatusCode.Accepted, (await _client.PostAsJsonAsync(Subscribe, Selection)).StatusCode);
        _billing.ReleaseCustomer.SetResult();
        await _billing.CreatingSubscription.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(HttpStatusCode.Accepted, (await _client.PostAsJsonAsync(Subscribe, Selection)).StatusCode);
        _billing.ReleaseSubscription.SetResult();
        Assert.AreEqual(HttpStatusCode.Created, (await first).StatusCode);
        var replay = await _client.PostAsJsonAsync(Subscribe, Selection);
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        var summary = (await replay.Content.ReadFromJsonAsync<SubscriptionResponse>())!.Subscription;
        Assert.AreEqual(1750L, summary.PriceInCents);
        Assert.AreEqual(30, summary.NextBillingDate!.Value.Day);
        Assert.AreEqual(1, _billing.Customers);
        Assert.AreEqual(1, _billing.Enrollments);
        _billing.State = "new_provider_state";
        var mine = (await _client.GetFromJsonAsync<MySubscriptionsResponse>(Mine))!.Subscriptions.Single();
        Assert.AreEqual(summary.Id, mine.Id);
        Assert.AreEqual(_billing.State, mine.State);
        _client.DefaultRequestHeaders.Authorization = new("Bearer", ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<MySubscriptionsResponse>(Mine))!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task LostCustomerAndEnrollmentRepliesAreRecoveredWithoutResending()
    {
        _billing.LoseReplies = true;
        var result = await _client.PostAsJsonAsync(Subscribe, Selection);
        Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
        Assert.AreEqual(88, (await result.Content.ReadFromJsonAsync<SubscriptionResponse>())!.Subscription.Id);
        Assert.AreEqual(1, _billing.Customers);
        Assert.AreEqual(1, _billing.Enrollments);
        Assert.AreEqual(2, _billing.Lost);
    }

    [DataTestMethod]
    [DataRow(201)]
    [DataRow(503)]
    public async Task UnreadableOrUnavailableCreateResponseTriggersReadNotRetry(int status)
    {
        _billing.BadEnrollmentStatus = status;
        var response = await _client.PostAsJsonAsync(Subscribe, Selection);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(88, (await response.Content.ReadFromJsonAsync<SubscriptionResponse>())!.Subscription.Id);
        Assert.AreEqual(1, _billing.Enrollments);
    }

    [TestMethod]
    public async Task FailedEnrollmentIsNotReportedAsSuccessful()
    {
        _billing.State = "failed_to_create";
        Assert.AreEqual(422, (int)(await _client.PostAsJsonAsync(Subscribe, Selection)).StatusCode);
        Assert.AreEqual(1, _billing.Enrollments);
    }

    [TestMethod]
    public async Task DelayedWriteIsSettledByWorkerUsingOnlyReads()
    {
        _billing.LoseReplies = _billing.HideSubscription = true;
        Assert.AreEqual(HttpStatusCode.Accepted, (await _client.PostAsJsonAsync(Subscribe, Selection)).StatusCode);
        using var scope = _host.Services.CreateScope();
        var worker = scope.ServiceProvider.GetRequiredService<IBillingReconciler>();
        _clock.Now = _clock.Now.AddMinutes(2);
        _billing.HideSubscription = false;
        var calls = _billing.Calls;
        await worker.RecoverPendingAsync(default);
        Assert.AreEqual(calls + 1, _billing.Calls);
        _clock.Now = _clock.Now.AddHours(2);
        await worker.RecoverPendingAsync(default);
        Assert.AreEqual(calls + 1, _billing.Calls, "Completed writes should no longer be polled.");
        Assert.AreEqual(1, _billing.Enrollments);
    }

    [TestMethod]
    public async Task RefusalReleasesOnlyEnrollmentAndDoesNotLeakDiagnostics()
    {
        _billing.Refuse = true;
        var rejected = await _client.PostAsJsonAsync(Subscribe, Selection);
        Assert.AreEqual(422, (int)rejected.StatusCode);
        Assert.IsFalse((await rejected.Content.ReadAsStringAsync()).Contains("sensitive"));
        _billing.Refuse = false;
        Assert.AreEqual(HttpStatusCode.Created, (await _client.PostAsJsonAsync(Subscribe, Selection)).StatusCode);
        Assert.AreEqual(1, _billing.Customers);
        Assert.AreEqual(2, _billing.Enrollments);
        _billing.WrongOwner = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _client.PostAsJsonAsync(Subscribe, Selection)).StatusCode);
        Assert.AreEqual(2, _billing.Enrollments);
    }

    [DataTestMethod]
    [DataRow(200, 502)]
    [DataRow(401, 502)]
    [DataRow(429, 503)]
    public async Task BadLookupIsNotAbsence(int upstream, int expected)
    {
        _billing.BadCustomerStatus = upstream;
        var result = await _client.PostAsJsonAsync(Subscribe, Selection);
        Assert.AreEqual(expected, (int)result.StatusCode);
        Assert.IsFalse((await result.Content.ReadAsStringAsync()).Contains("sensitive"));
        Assert.AreEqual(0, _billing.Customers);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public AssertFailedException? Failure;
        public int Calls, Customers, Enrollments, Lost, BadCustomerStatus, BadEnrollmentStatus;
        public bool PauseWrites, LoseReplies, Refuse, HideSubscription, WrongOwner, FullFirstPage, RepeatPage;
        public string State = "active";
        public readonly TaskCompletionSource CreatingCustomer = new(), CreatingSubscription = new(),
            ReleaseCustomer = new(), ReleaseSubscription = new();
        private string? _customer, _enrollment;
        private const string Base = "https://billing.invalid:8443/stub";
        private const string Product = """{"handle":"annual","name":"Annual","price_in_cents":2000,"interval":12,"interval_unit":"month","product_family":{"handle":"test-family"}}""";
        private string Customer => JsonSerializer.Serialize(new { id = 17, reference = _customer });
        private string SubscriptionOwner => WrongOwner ? "{\"id\":999,\"reference\":\"other\"}" : Customer;
        private string Subscription => $$$"""{"subscription":{"id":88,"reference":"{{{_enrollment}}}","state":"{{{State}}}","customer":{{{SubscriptionOwner}}},"product":{{{Product}}},"currency":"EUR","product_price_in_cents":1750,"next_assessment_at":"2030-11-30T12:00:00+02:00"}}""";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            try { return await RespondAsync(request, ct); }
            catch (AssertFailedException ex) { Failure = ex; throw; }
        }

        private async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            Assert.AreEqual("Basic", request.Headers.Authorization!.Scheme);
            Assert.IsTrue(request.Headers.Authorization.Parameter == Convert.ToBase64String(Encoding.UTF8.GetBytes("synthetic-test-key:x")));
            var uri = request.RequestUri!;
            StringAssert.StartsWith(uri.AbsoluteUri, Base + "/");
            var query = QueryHelpers.ParseQuery(uri.Query);
            HttpResponseMessage Json(string text, int code = 200) => new((HttpStatusCode)code)
            {
                Content = new StringContent(text, Encoding.UTF8, "application/json"), RequestMessage = request
            };
            switch ((request.Method.Method, uri.AbsolutePath))
            {
                case ("GET", "/stub/products.json"):
                    Assert.AreEqual("200", query["per_page"].ToString());
                    if (RepeatPage || FullFirstPage && query["page"] == "1")
                        return Json("[" + string.Join(',', Enumerable.Repeat("{\"product\":" + Product.Replace("test-family", "other") + "}", 200)) + "]");
                    var items = new[] { Product, Product.Replace("annual", "foreign").Replace("test-family", "other"),
                        Product.Replace("annual", "retired").Insert(1, "\"archived_at\":\"2019-10-10T00:00:00Z\","),
                        Product.Replace("annual", "card").Insert(1, "\"require_credit_card\":true,") };
                    return Json("[" + string.Join(',', items.Select(p => "{\"product\":" + p + "}")) + "]");
                case ("GET", "/stub/customers/lookup.json"):
                    if (BadCustomerStatus != 0) return Json("{\"sensitive\":true}", BadCustomerStatus);
                    return _customer != null && query["reference"] == _customer ? Json("{\"customer\":" + Customer + "}") : Json("{}", 404);
                case ("POST", "/stub/customers.json"):
                    Interlocked.Increment(ref Customers);
                    if (PauseWrites) { CreatingCustomer.TrySetResult(); await ReleaseCustomer.Task.WaitAsync(ct); }
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    _customer = customer.GetProperty("reference").GetString();
                    if (LoseReplies) { Lost++; throw new HttpRequestException("connection reset"); }
                    return Json("{\"customer\":" + Customer + "}", 201);
                case ("GET", "/stub/subscriptions/lookup.json"):
                    return !HideSubscription && _enrollment != null && query["reference"] == _enrollment ? Json(Subscription) : Json("", 404);
                case ("GET", "/stub/customers/17/subscriptions.json"):
                    return Json(HideSubscription || _enrollment == null ? "[]" : "[" + Subscription + "]");
                case ("POST", "/stub/subscriptions.json"):
                    Interlocked.Increment(ref Enrollments);
                    if (PauseWrites) { CreatingSubscription.TrySetResult(); await ReleaseSubscription.Task.WaitAsync(ct); }
                    var sub = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("subscription");
                    Assert.AreEqual(17, sub.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("annual", sub.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", sub.GetProperty("payment_collection_method").GetString());
                    Assert.AreEqual(4, sub.EnumerateObject().Count(), string.Join(",", sub.EnumerateObject().Select(x => x.Name)));
                    if (Refuse) return Json("{\"errors\":[\"sensitive\"]}", 422);
                    _enrollment = sub.GetProperty("reference").GetString();
                    if (LoseReplies) { Lost++; throw new HttpRequestException("connection reset"); }
                    if (BadEnrollmentStatus != 0) return Json("{\"subscription\":42}", BadEnrollmentStatus);
                    return Json(Subscription, 201);
                default: throw new AssertFailedException("Unexpected billing route");
            }
        }
    }
}
