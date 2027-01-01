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
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionsTest
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly BillingHandler _billing = new();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _api = null!;

    [TestInitialize]
    public void Start()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Maxio:ApiKey", _billing.Key)
                .UseSetting("Maxio:BaseUrl", "https://billing.invalid/test")
                .UseSetting("Maxio:Subdomain", "unused")
                .UseSetting("Maxio:ProductFamilyHandle", "test-family");
            builder.ConfigureServices(services =>
                services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => _billing));
        });
        _api = ProgramTest.CreateHttpsClient(_factory);
    }

    [TestCleanup]
    public void Stop()
    {
        _api.Dispose();
        _factory.Dispose();
    }

    [TestMethod]
    public async Task RequiresBearerEvenWithLoginCookie()
    {
        await LoginAsync();
        _api.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _api.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _api.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(0, _billing.Requests);
    }

    [TestMethod]
    public async Task OnlyOffersEligiblePlansAndRejectsForgedRequestsBeforeCreatingCustomers()
    {
        await LoginAsync();
        var plans = await _api.GetFromJsonAsync<JsonElement>("/api/subscription-plans");
        var plan = plans.GetProperty("plans").EnumerateArray().Single();
        Assert.AreEqual("monthly", plan.GetProperty("productHandle").GetString());
        Assert.AreEqual("EUR", plan.GetProperty("currency").GetString());
        Assert.AreEqual(1350, plan.GetProperty("priceInCents").GetInt32());

        foreach (var handle in new[] { "", "  ", "unknown", "retired", "outside", "card-only" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(handle)).StatusCode);

        var forged = new { productHandle = "monthly", userId = "someone-else", customerId = 12 };
        Assert.AreEqual(HttpStatusCode.BadRequest, (await _api.PostAsJsonAsync("/api/subscriptions", forged)).StatusCode);
        Assert.AreEqual(0, _billing.CustomerWrites);
        Assert.AreEqual(0, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConcurrentEnrollmentCreatesOnceAndAccountReadsLiveBillingData()
    {
        await LoginAsync();
        Assert.AreEqual(0, (await AccountAsync()).Length);
        var responses = await Task.WhenAll(SubscribeAsync(), SubscribeAsync());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK },
            responses.Select(r => r.StatusCode).ToArray());
        foreach (var response in responses)
        {
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            var subscription = body.GetProperty("subscription").Deserialize<ShopperSubscription>(JsonOptions)!;
            Assert.AreEqual(42L, subscription.Id);
            Assert.AreEqual("monthly", subscription.Plan.ProductHandle);
            Assert.AreEqual(1199L, subscription.Plan.PriceInCents);
            Assert.AreEqual("active", subscription.State);
            Assert.AreEqual(_billing.NextAssessment, subscription.NextBillingDate);
        }

        _billing.State = "past_due";
        Assert.AreEqual("past_due", (await AccountAsync()).Single().State);
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);

        await LoginAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await AccountAsync()).Length);
        _billing.ReturnForeignCustomer = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _api.GetAsync("/api/my-subscriptions")).StatusCode);
    }

    [TestMethod]
    public async Task RecoversFromLostResponseWithoutRepeatingTheWrite()
    {
        await LoginAsync();
        _billing.LoseResponse = true;
        var result = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, result.StatusCode);
        Assert.IsFalse((await result.Content.ReadAsStringAsync()).Contains(_billing.Key));
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ReconcilesConcurrentProviderWritesByReadingBackTheOwner()
    {
        await LoginAsync();
        _billing.Duplicate = true;
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(42L, (await AccountAsync()).Single().Id);
    }

    [TestMethod]
    public async Task DoesNotTreatAnUnconfirmedConflictAsSuccess()
    {
        await LoginAsync();
        _billing.Duplicate = true;
        _billing.HideSubscription = true;
        Assert.AreEqual(HttpStatusCode.Conflict, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task RateLimitStopsEnrollmentAndSignalsBackoff()
    {
        await LoginAsync();
        _billing.RateLimited = true;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsTrue(response.Headers.RetryAfter?.Delta > TimeSpan.Zero);
        Assert.AreEqual(1, _billing.Requests);
        Assert.AreEqual(0, _billing.CustomerWrites);
    }

    private async Task LoginAsync(string username = "demouser@microsoft.com")
    {
        var login = await _api.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var auth = await login.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(auth!.Result);
        _api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
    }

    private Task<HttpResponseMessage> SubscribeAsync(string productHandle = "monthly") =>
        _api.PostAsJsonAsync("/api/subscriptions", new { productHandle });

    private async Task<ShopperSubscription[]> AccountAsync()
    {
        var account = await _api.GetFromJsonAsync<JsonElement>("/api/my-subscriptions");
        return account.GetProperty("subscriptions").Deserialize<ShopperSubscription[]>(JsonOptions)!;
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public readonly string Key = Guid.NewGuid().ToString();
        public readonly DateTimeOffset NextAssessment = DateTimeOffset.UtcNow.AddMonths(1);
        public string State = "active";
        public bool ReturnForeignCustomer;
        public bool LoseResponse;
        public bool Duplicate;
        public bool HideSubscription;
        public bool RateLimited;
        public int Requests;
        public int CustomerWrites;
        public int SubscriptionWrites;
        private string? _reference;
        private object Customer => new { id = 71, reference = _reference };

        private static object Product(string handle = "monthly", string family = "test-family", bool card = false, bool archived = false) =>
            new
            {
                handle,
                name = "Monthly",
                price_in_cents = 1350,
                interval = 1,
                interval_unit = "month",
                product_family = new { handle = family },
                require_credit_card = card,
                archived_at = archived ? DateTimeOffset.UtcNow : (DateTimeOffset?)null
            };

        private object Subscription => new
        {
            subscription = new
            {
                id = 42,
                customer = Customer,
                product = Product(),
                product_price_in_cents = 1199,
                currency = "EUR",
                state = State,
                next_assessment_at = NextAssessment
            }
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            var auth = request.Headers.Authorization;
            Assert.AreEqual("Basic", auth?.Scheme);
            Assert.AreEqual($"{Key}:X", Encoding.UTF8.GetString(Convert.FromBase64String(auth!.Parameter!)));
            Assert.AreEqual("billing.invalid", request.RequestUri!.Host);
            var url = request.RequestUri;
            if (RateLimited) return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            if (request.Method == HttpMethod.Get)
            {
                switch (url.AbsolutePath)
                {
                    case "/test/site.json":
                        return Json(new { site = new { currency = "EUR" } });
                    case "/test/product_families/handle:test-family/products.json":
                        return Json(new[]
                        {
                            new { product = Product() },
                            new { product = Product("outside", "other-family") },
                            new { product = Product("retired", archived: true) },
                            new { product = Product("card-only", card: true) }
                        });
                    case "/test/customers/lookup.json":
                        return ReturnForeignCustomer || (_reference != null && url.Query == $"?reference={_reference}")
                            ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                    case "/test/customers/71/subscriptions.json":
                        return Json(SubscriptionWrites > 0 && !HideSubscription ? new[] { Subscription } : Array.Empty<object>());
                }
            }

            Assert.AreEqual(HttpMethod.Post, request.Method);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Assert.IsTrue(body.GetProperty("uniqueness_token").GetString()!.Length >= 32);
            if (url.AbsolutePath == "/test/customers.json")
            {
                Interlocked.Increment(ref CustomerWrites);
                var customer = body.GetProperty("customer");
                Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                _reference = customer.GetProperty("reference").GetString();
                return Duplicate ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) : Json(new { customer = Customer });
            }

            Assert.AreEqual("/test/subscriptions.json", url.AbsolutePath);
            var signup = body.GetProperty("subscription");
            Assert.AreEqual(71, signup.GetProperty("customer_id").GetInt32());
            Assert.AreEqual("monthly", signup.GetProperty("product_handle").GetString());
            Assert.AreEqual("remittance", signup.GetProperty("payment_collection_method").GetString());
            await Task.Delay(20, ct);
            Interlocked.Increment(ref SubscriptionWrites);
            if (LoseResponse) throw new HttpRequestException(Key);
            return Duplicate ? new HttpResponseMessage(HttpStatusCode.Conflict) : Json(Subscription, HttpStatusCode.Created);
        }

        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(value) };
    }
}
