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
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public sealed class SubscriptionTests
{
    private readonly BillingHandler _billing = new();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void SetUp()
    {
        var name = Guid.NewGuid().ToString("N");
        _factory = ProgramTest.CreateFactory().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<DbContextOptions<CatalogContext>>();
            services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
            services.AddDbContext<CatalogContext>(o => o.UseInMemoryDatabase("catalog-" + name));
            services.AddDbContext<AppIdentityDbContext>(o => o.UseInMemoryDatabase("identity-" + name));
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => _billing);
        }));
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), HandleCookies = false
        });
    }

    [TestCleanup]
    public void CleanUp()
    {
        _client?.Dispose();
        _factory?.Dispose();
    }

    private async Task LoginAsync(string username = "demouser@microsoft.com")
    {
        using var login = await _client.PostAsJsonAsync("/api/authenticate",
            new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var body = await login.Content.ReadFromJsonAsync<JsonElement>();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer", body.GetProperty("token").GetString());
    }

    private Task<HttpResponseMessage> SubscribeAsync(string productHandle = "monthly") =>
        _client.PostAsJsonAsync("/api/subscriptions", new { productHandle });

    private async Task<MySubscriptionsResponse> MineAsync() =>
        (await _client.GetFromJsonAsync<MySubscriptionsResponse>("/api/my-subscriptions"))!;

    [TestMethod]
    public async Task RequiresBearerAndRejectsUnlistedPlansBeforeWriting()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, _billing.Requests);
        await LoginAsync();
        Assert.AreEqual(0, (await MineAsync()).Subscriptions.Count);
        var catalog = await _client.GetFromJsonAsync<SubscriptionPlansResponse>("/api/subscription-plans");
        Assert.AreEqual(new SubscriptionPlan("monthly", "Monthly", 1234, 1, "month"), catalog!.Plans.Single());
        Assert.IsFalse(catalog.IsTruncated);
        foreach (var handle in new[] { "", "other-family", "retired", "nonexistent" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(handle)).StatusCode);
        var spoof = await _client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "monthly", customerId = 7 });
        Assert.AreEqual(HttpStatusCode.BadRequest, spoof.StatusCode);
        Assert.AreEqual(0, _billing.Customers + _billing.Subscriptions);
    }

    [TestMethod]
    public async Task ConcurrentClicksCreateOnceAndReadFreshAccountDataWithoutLocalRecords()
    {
        await LoginAsync();
        _billing.DelayWrites = true;
        var responses = await Task.WhenAll(SubscribeAsync(), SubscribeAsync());
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        foreach (var response in responses)
        {
            var result = (await response.Content.ReadFromJsonAsync<SubscribeResponse>())!;
            Assert.AreEqual(83, result.Subscription.Id);
            Assert.AreEqual("active", result.Subscription.State);
            Assert.AreEqual(1234L, result.Subscription.Plan.PriceInCents);
            Assert.AreEqual(DateTimeOffset.Parse("2030-10-01T00:00:00Z"), result.Subscription.NextBillingDate);
        }

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        db.BillingClaims.RemoveRange(await db.BillingClaims.ToListAsync());
        await db.SaveChangesAsync();

        _billing.State = "paused";
        Assert.AreEqual("paused", (await MineAsync()).Subscriptions.Single().State);
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.Customers);
        Assert.AreEqual(1, _billing.Subscriptions);
        await LoginAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await MineAsync()).Subscriptions.Count);
    }

    [TestMethod]
    [DataRow("customer")]
    [DataRow("subscription")]
    public async Task ReconcilesLostCreateResponseWithoutResending(string write)
    {
        await LoginAsync();
        _billing.LoseResponse = write;
        var result = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.Created, result.StatusCode);
        Assert.AreEqual(83, (await MineAsync()).Subscriptions.Single().Id);
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.Customers);
        Assert.AreEqual(1, _billing.Subscriptions);
    }

    [TestMethod]
    public async Task RejectionReleasesClaimAndDoesNotLeakProviderDetails()
    {
        await LoginAsync();
        _billing.Refuse = true;
        var refusal = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, refusal.StatusCode);
        Assert.IsFalse((await refusal.Content.ReadAsStringAsync()).Contains("private reason"));
        _billing.Refuse = false;
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.Customers);
        Assert.AreEqual(2, _billing.Subscriptions);
    }

    [TestMethod]
    public async Task MalformedSuccessIsNotAnEmptyCatalog()
    {
        await LoginAsync();
        _billing.Malformed = true;
        var result = await _client.GetAsync("/api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.BadGateway, result.StatusCode);
    }

    [TestMethod]
    public async Task UnconfirmedWriteIsNotRepeatedWhileWaitingForVisibility()
    {
        await LoginAsync();
        _billing.LoseResponse = "subscription";
        _billing.HideSubscription = true;
        Assert.AreEqual(HttpStatusCode.Conflict, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await SubscribeAsync()).StatusCode);
        _billing.HideSubscription = false;
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.Subscriptions);
    }

    [TestMethod]
    public async Task ReportsTruncationAndDoesNotEnrollAnUnverifiedPlan()
    {
        await LoginAsync();
        _billing.EndlessPages = true;
        var catalog = await _client.GetFromJsonAsync<SubscriptionPlansResponse>("/api/subscription-plans");
        Assert.IsTrue(catalog!.IsTruncated);
        Assert.AreEqual(20, _billing.Requests);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await SubscribeAsync("missing")).StatusCode);
        Assert.AreEqual(0, _billing.Customers);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public int Requests, Customers, Subscriptions;
        public bool DelayWrites, Refuse, Malformed, HideSubscription, EndlessPages;
        public string? LoseResponse;
        public string State = "active";
        private string? _account;
        private string? _subscription;
        private object Customer => new { id = 42, reference = _account };
        private static object Product => new
        {
            handle = "monthly", name = "Monthly", price_in_cents = 1234, interval = 1,
            interval_unit = "month", product_family = new { handle = "test-family" }
        };
        private object Subscription => new
        {
            subscription = new
            {
                customer = Customer, reference = _subscription, product = Product, id = 83,
                state = State, next_assessment_at = "2030-10-01T00:00:00Z", currency = "USD"
            }
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            var query = QueryHelpers.ParseQuery(uri.Query);
            var path = Uri.UnescapeDataString(uri.AbsolutePath);
            if (request.Method == HttpMethod.Get)
            {
                switch (path)
                {
                    case "/test-site/product_families/handle:test-family/products.json":
                        if (Malformed) return Json(new[] { new { } });
                        if (EndlessPages)
                        {
                            Assert.AreEqual((Requests - 1) % 20 + 1, int.Parse(query["page"].ToString()));
                            return Json(Enumerable.Repeat(new { product = Product }, 200));
                        }
                        return Json(new object[]
                        {
                            new { product = Product },
                            new { product = new { handle = "other-family", product_family = new { handle = "different" } } },
                            new { product = new { handle = "retired", product_family = new { handle = "test-family" },
                                archived_at = "2020-01-01T00:00:00Z" } }
                        });
                    case "/test-site/customers/lookup.json":
                        return _account != null && query["reference"] == _account
                            ? Json(new { customer = Customer }) : Json(new { }, HttpStatusCode.NotFound);
                    case "/test-site/customers/42/subscriptions.json":
                        return Json(_subscription == null || HideSubscription ? Array.Empty<object>() : new[] { Subscription });
                }
            }

            Assert.AreEqual(HttpMethod.Post, request.Method);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
            if (DelayWrites) await Task.Delay(100, ct);
            if (path == "/test-site/customers.json")
            {
                Interlocked.Increment(ref Customers);
                var customer = body.GetProperty("customer");
                Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                _account = customer.GetProperty("reference").GetString();
                if (LoseResponse == "customer") throw new HttpRequestException("Connection lost");
                return Json(new { customer = Customer }, HttpStatusCode.Created);
            }

            Assert.AreEqual("/test-site/subscriptions.json", path);
            Interlocked.Increment(ref Subscriptions);
            var item = body.GetProperty("subscription");
            Assert.AreEqual(42, item.GetProperty("customer_id").GetInt32());
            Assert.AreEqual("monthly", item.GetProperty("product_handle").GetString());
            Assert.AreEqual("remittance", item.GetProperty("payment_collection_method").GetString());
            if (Refuse) return Json(new { errors = new[] { "private reason" } }, HttpStatusCode.UnprocessableEntity);
            _subscription = item.GetProperty("reference").GetString();
            if (LoseResponse == "subscription") throw new HttpRequestException("Connection lost");
            return Json(Subscription, HttpStatusCode.Created);
        }

        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(value) };
    }
}
