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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private readonly BillingHandler _handler = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Start()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host.ConfigureServices(services =>
        {
            services.PostConfigure<MaxioOptions>(settings =>
            {
                settings.ApiKey = "test-only";
                settings.ProductFamilyHandle = "memberships";
                settings.BaseUrl = "https://billing.invalid/prefix";
            });
            services.AddHttpClient(nameof(MaxioClient)).ConfigurePrimaryHttpMessageHandler(() => _handler);
        }));
        _client = _app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = false,
            AllowAutoRedirect = false
        });
    }

    [TestCleanup]
    public void Stop()
    {
        _client.Dispose();
        _app.Dispose();
    }

    private async Task SignInAsync(string username = "demouser@microsoft.com")
    {
        var result = await _client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var auth = await result.Content.ReadFromJsonAsync<JsonElement>();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.GetProperty("token").GetString());
    }

    private Task<HttpResponseMessage> SubscribeAsync(string productHandle = "plus") =>
        _client.PostAsJsonAsync("/api/subscriptions", new { productHandle });

    [TestMethod]
    public async Task RequiresBearerOnAllRoutes()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, _handler.Requests);
    }

    [TestMethod]
    public async Task OnlyOffersEnrollableFamilyProductsAndRejectsIdentityOverridesBeforeWriting()
    {
        await SignInAsync();
        var plans = await _client.GetFromJsonAsync<JsonElement>("/api/subscription-plans");
        var plan = plans.GetProperty("plans").EnumerateArray().Single().Deserialize<SubscriptionPlan>(new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.AreEqual(new SubscriptionPlan("plus", "Plus", 6000, 3, "month"), plan);
        foreach (var handle in new[] { " ", "foreign", "retired", "card", "unknown" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(handle)).StatusCode);
        var spoof = await _client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "plus", customerId = 5 });
        Assert.AreEqual(HttpStatusCode.BadRequest, spoof.StatusCode);
        Assert.AreEqual(0, _handler.Customers);
        Assert.AreEqual(0, _handler.Enrollments);
    }

    [TestMethod]
    public async Task ConcurrentSubmitsCreateOneSubscriptionAndListOnlyTheCurrentShoppersLiveData()
    {
        await SignInAsync();
        var results = await Task.WhenAll(SubscribeAsync(), SubscribeAsync());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, results.Select(r => r.StatusCode).ToArray());
        foreach (var result in results)
        {
            var response = await result.Content.ReadFromJsonAsync<JsonElement>();
            var subscription = response.GetProperty("subscription").Deserialize<Subscription>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.AreEqual(42L, subscription.Id);
            Assert.AreEqual(5100L, subscription.Plan.PriceInCents);
            Assert.AreEqual("active", subscription.State);
            Assert.AreEqual("EUR", subscription.Currency);
            Assert.AreEqual(DateTimeOffset.Parse("2027-08-01T12:34:00-03:00"), subscription.NextBillingAt);
        }
        _handler.State = "paused";
        var mine = await _client.GetFromJsonAsync<JsonElement>("/api/my-subscriptions");
        Assert.AreEqual("paused", mine.GetProperty("subscriptions").EnumerateArray().Single().GetProperty("state").GetString());
        await SignInAsync("admin@microsoft.com");
        var other = await _client.GetFromJsonAsync<JsonElement>("/api/my-subscriptions");
        Assert.AreEqual(0, other.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(1, _handler.Customers);
        Assert.AreEqual(1, _handler.Enrollments);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Conflict)]
    [DataRow(HttpStatusCode.GatewayTimeout)]
    public async Task ReconcilesAmbiguousCreateWithoutAnotherWrite(HttpStatusCode status)
    {
        await SignInAsync();
        _handler.LostResponse = status;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _handler.Enrollments);
    }

    [TestMethod]
    public async Task DoesNotAssumeAnUnconfirmedWriteSucceeded()
    {
        await SignInAsync();
        _handler.LostResponse = HttpStatusCode.UnprocessableEntity;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.AreEqual(1, _handler.Enrollments);
    }

    [TestMethod]
    public async Task ThrottlingBacksOffWithoutLeakingTheProviderResponse()
    {
        await SignInAsync();
        _handler.Throttled = true;
        for (var i = 0; i < 2; i++)
        {
            var response = await SubscribeAsync();
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("sensitive"));
        }
        Assert.AreEqual(1, _handler.Requests);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public int Requests, Customers, Enrollments;
        public string State = "active";
        public HttpStatusCode? LostResponse;
        public bool Throttled;
        private string? _customerReference, _subscriptionReference;
        private object Customer => new { id = 17, reference = _customerReference };
        private static object Product(string handle, string family = "memberships", bool card = false, string? archived = null) =>
            new { handle, name = "Plus", price_in_cents = 6000, interval = 3, interval_unit = "month", require_credit_card = card,
                archived_at = archived, product_family = new { handle = family } };
        private object Enrollment => new { subscription = new { id = 42, state = State, currency = "EUR", customer = Customer,
            product = Product("plus"), product_price_in_cents = 5100, next_assessment_at = "2027-08-01T12:34:00-03:00" } };

        private static HttpResponseMessage Json(object value) => new() { Content = JsonContent.Create(value) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-only:X")), request.Headers.Authorization!.ToString());
            if (Throttled) return new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("sensitive") };
            if (request.Method == HttpMethod.Get)
            {
                switch (uri.AbsolutePath)
                {
                    case "/prefix/product_families/handle:memberships/products.json":
                        return Json(new[] { Product("plus"), Product("foreign", "elsewhere"), Product("card", card: true),
                            Product("retired", archived: "2025-01-01T00:00:00Z") }.Select(product => new { product }));
                    case "/prefix/customers/lookup.json":
                        return uri.Query == "?reference=" + _customerReference ? Json(new { customer = Customer }) : new(HttpStatusCode.NotFound);
                    case "/prefix/customers/17/subscriptions.json":
                        return Json(Enrollments == 0 ? Array.Empty<object>() : new[] { Enrollment });
                    case "/prefix/subscriptions/lookup.json":
                        Assert.AreEqual("?reference=" + _subscriptionReference, uri.Query);
                        return LostResponse == HttpStatusCode.UnprocessableEntity ? new(HttpStatusCode.NotFound) : Json(Enrollment);
                }
            }
            Assert.AreEqual(HttpMethod.Post, request.Method);
            var payload = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Assert.IsTrue(Guid.TryParse(payload.GetProperty("uniqueness_token").GetString(), out _));
            if (uri.AbsolutePath == "/prefix/customers.json")
            {
                Interlocked.Increment(ref Customers);
                var customer = payload.GetProperty("customer");
                Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                _customerReference = customer.GetProperty("reference").GetString();
                Assert.IsFalse(string.IsNullOrWhiteSpace(_customerReference));
                return Json(new { customer = Customer });
            }
            Assert.AreEqual("/prefix/subscriptions.json", uri.AbsolutePath);
            Interlocked.Increment(ref Enrollments);
            var subscription = payload.GetProperty("subscription");
            Assert.AreEqual(_customerReference, subscription.GetProperty("customer_reference").GetString());
            Assert.AreEqual("plus", subscription.GetProperty("product_handle").GetString());
            _subscriptionReference = subscription.GetProperty("reference").GetString();
            return LostResponse.HasValue ? new HttpResponseMessage(LostResponse.Value) : Json(Enrollment);
        }
    }
}
