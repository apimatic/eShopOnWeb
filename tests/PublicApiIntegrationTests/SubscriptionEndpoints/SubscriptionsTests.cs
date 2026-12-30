using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionsTests
{
    private readonly BillingTransport _billing = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Start()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            ProgramTest.ConfigureTestBilling(builder);
            builder.ConfigureServices(services =>
            {
                var database = Guid.NewGuid().ToString("N");
                services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase(database));
                services.AddHttpClient(nameof(MaxioAdvancedBillingClient))
                    .ConfigurePrimaryHttpMessageHandler(() => _billing);
            });
        });
        _client = _app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
    }

    [TestCleanup]
    public void Stop()
    {
        _client?.Dispose();
        _app.Dispose();
    }

    private Task<HttpResponseMessage> Subscribe(string handle = "monthly") =>
        _client.PostAsJsonAsync("/api/subscriptions", new { productHandle = handle, customerId = 777, email = "other@example.org" });

    [TestMethod]
    public async Task AllRoutesRequireBearer()
    {
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, _billing.Calls);
    }

    [TestMethod]
    public async Task OnlyOfferedPlansCanBePurchased()
    {
        var catalog = await _client.GetFromJsonAsync<JsonElement>("/api/subscription-plans");
        var plan = catalog.GetProperty("plans").EnumerateArray().Single();
        Assert.AreEqual("monthly", plan.GetProperty("handle").GetString());
        Assert.AreEqual(1234, plan.GetProperty("priceInCents").GetInt32());
        foreach (var handle in new[] { "", " ", "archived", "elsewhere", "requires-card", "absent" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await Subscribe(handle)).StatusCode);
        Assert.AreEqual(0, _billing.CustomerWrites);
        Assert.AreEqual(0, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConcurrentPostsHaveOneCustomerAndOneEnrollment()
    {
        var responses = await Task.WhenAll(Subscribe(), Subscribe(), Subscribe());
        foreach (var response in responses)
        {
            response.EnsureSuccessStatusCode();
            var detail = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
            Assert.AreEqual(32, detail.GetProperty("id").GetInt32());
            Assert.AreEqual("active", detail.GetProperty("state").GetString());
            Assert.AreEqual(1200, detail.GetProperty("plan").GetProperty("priceInCents").GetInt32());
            Assert.AreEqual(2030, detail.GetProperty("nextBillingDate").GetDateTimeOffset().Year);
        }

        (await Subscribe()).EnsureSuccessStatusCode();
        Assert.AreEqual("demouser@microsoft.com", _billing.CustomerEmail);
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
        Assert.AreEqual(91, _billing.SubscribedCustomer);

        // An empty local database of claims must not hide Maxio records or allow another charge.
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        db.BillingClaims.RemoveRange(await db.BillingClaims.ToListAsync());
        await db.SaveChangesAsync();
        var mine = await _client.GetFromJsonAsync<JsonElement>("/api/my-subscriptions");
        Assert.AreEqual(1, mine.GetProperty("subscriptions").GetArrayLength());
        (await Subscribe()).EnsureSuccessStatusCode();
        Assert.AreEqual(1, _billing.SubscriptionWrites);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        var theirs = await _client.GetFromJsonAsync<JsonElement>("/api/my-subscriptions");
        Assert.AreEqual(0, theirs.GetProperty("subscriptions").GetArrayLength());
    }

    [TestMethod]
    [DataRow("customer")]
    [DataRow("subscription")]
    public async Task LostResponseIsReconciledWithoutResending(string drop)
    {
        _billing.DropResponse = drop;
        (await Subscribe()).EnsureSuccessStatusCode();
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        Assert.AreEqual(2, await db.BillingClaims.CountAsync(c => c.ProviderId != null));
    }

    [TestMethod]
    public async Task CatalogContinuesPastAFullPage()
    {
        _billing.FullFirstPage = true;
        var catalog = await _client.GetFromJsonAsync<JsonElement>("/api/subscription-plans");
        Assert.AreEqual("monthly", catalog.GetProperty("plans")[0].GetProperty("handle").GetString());
        Assert.AreEqual(2, _billing.Calls);
        Assert.IsFalse(catalog.GetProperty("isTruncated").GetBoolean());
    }

    [TestMethod]
    public async Task PendingEnrollmentIsReadAgainBeforeConfirmation()
    {
        _billing.Pending = true;
        var response = await Subscribe();
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual("active", result.GetProperty("subscription").GetProperty("state").GetString());
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task WorkerConfirmsDelayedEnrollmentWithoutPostingAgain()
    {
        _billing.DropResponse = "subscription";
        _billing.HideEnrollment = true;
        Assert.AreEqual(HttpStatusCode.Conflict, (await Subscribe()).StatusCode);
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var pending = await db.BillingClaims.SingleAsync(c => c.ProviderId == null);
        db.Entry(pending).Property(c => c.CreatedUtc).CurrentValue = DateTime.UtcNow.AddMinutes(-2);
        await db.SaveChangesAsync();
        _billing.HideEnrollment = false;
        await scope.ServiceProvider.GetRequiredService<BillingWrites>().ReconcileAsync(default);
        Assert.AreEqual(32, pending.ProviderId);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task RejectedWriteReleasesClaimAndRedactsDetails()
    {
        _billing.Reject = true;
        var response = await Subscribe();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("sensitive"));
        _billing.Reject = false;
        (await Subscribe()).EnsureSuccessStatusCode();
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(2, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task MalformedProviderResponseIsNotAnEmptyCatalog()
    {
        _billing.Malformed = true;
        var response = await _client.GetAsync("/api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("sensitive"));
    }

    private sealed class BillingTransport : HttpMessageHandler
    {
        private static readonly object Product = new
        {
            handle = "monthly", name = "Monthly", interval = 1, interval_unit = "month", price_in_cents = 1234
        };
        private volatile string? _reference;
        private volatile string? _enrollment;
        public int Calls;
        public int CustomerWrites;
        public int SubscriptionWrites;
        public string? CustomerEmail;
        public int SubscribedCustomer;
        public string? DropResponse;
        public bool Reject;
        public bool Malformed;
        public bool FullFirstPage;
        public bool Pending;
        public bool HideEnrollment;

        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(value) };

        private object Customer => new { customer = new { id = 91, reference = _reference } };
        private object Enrollment => new
        {
            subscription = new
            {
                id = 32, customer = new { id = 91 }, product = Product, product_price_in_cents = 1200,
                state = "active", currency = "USD", next_assessment_at = "2030-02-01T00:00:00Z", reference = _enrollment
            }
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            var path = Uri.UnescapeDataString(uri.AbsolutePath);
            if (request.Method == HttpMethod.Get)
            {
                switch (path)
                {
                    case "/proxy/product_families/handle:test-family/products.json":
                        if (FullFirstPage && uri.Query.Contains("page=1&"))
                            return Json(Enumerable.Repeat(new { product = new { require_credit_card = true } }, 200));
                        if (Malformed)
                            return Json(new[] { new { sensitive = true } });
                        return Json(new object[]
                        {
                            new { product = Product },
                            new { product = new { handle = "archived", archived_at = "2025-01-01T00:00:00Z" } },
                            new { product = new { handle = "requires-card", require_credit_card = true } },
                            new { product = new { handle = "elsewhere", product_family = new { handle = "outside" } } }
                        });
                    case "/proxy/customers/lookup.json":
                        return _reference != null && uri.Query == "?reference=" + _reference
                            ? Json(Customer) : Json(new { }, HttpStatusCode.NotFound);
                    case "/proxy/customers/91/subscriptions.json":
                        return Json(_enrollment == null || HideEnrollment ? Array.Empty<object>() : new[] { Enrollment });
                }
            }

            Assert.AreEqual(HttpMethod.Post, request.Method);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            await Task.Delay(80, ct);
            if (path == "/proxy/customers.json")
            {
                Interlocked.Increment(ref CustomerWrites);
                var customer = body.GetProperty("customer");
                CustomerEmail = customer.GetProperty("email").GetString();
                _reference = customer.GetProperty("reference").GetString();
                if (DropResponse == "customer")
                    throw new HttpRequestException();
                return Json(Customer);
            }

            Assert.AreEqual("/proxy/subscriptions.json", path);
            Interlocked.Increment(ref SubscriptionWrites);
            if (Reject)
                return Json(new { errors = new[] { "sensitive" } }, HttpStatusCode.UnprocessableEntity);
            var subscription = body.GetProperty("subscription");
            Assert.AreEqual("monthly", subscription.GetProperty("product_handle").GetString());
            Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
            SubscribedCustomer = subscription.GetProperty("customer_id").GetInt32();
            _enrollment = subscription.GetProperty("reference").GetString();
            if (DropResponse == "subscription")
                throw new HttpRequestException();
            if (Pending)
                return Json(new { subscription = new { id = 32, product = Product, state = "pending" } });
            return Json(Enrollment);
        }
    }
}
