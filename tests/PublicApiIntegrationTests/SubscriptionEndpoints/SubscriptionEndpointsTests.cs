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
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTests
{
    private readonly BillingHandler _billing = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<MaxioOptions>(options =>
                {
                    options.BaseUrl = "https://example.invalid/billing";
                    options.ApiKey = "test-only";
                    options.Subdomain = "";
                    options.ProductFamilyHandle = "test-family";
                });
                services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => _billing);
            }));
        _client = ProgramTest.CreateHttpsClient(_app);
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client.Dispose();
        _app.Dispose();
    }

    private async Task LoginAsync(string username = "demouser@microsoft.com")
    {
        var response = await _client.PostAsJsonAsync("/api/authenticate",
            new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var auth = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(auth!.Result);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
    }

    private Task<HttpResponseMessage> SubscribeAsync(string handle = "monthly") =>
        _client.PostAsJsonAsync("/api/subscriptions", new
        {
            productHandle = handle, customerId = 999, userId = "someone-else", email = "other@example.org"
        });

    private async Task<JsonElement> AccountAsync() =>
        (await _client.GetFromJsonAsync<JsonElement>("/api/my-subscriptions")).GetProperty("subscriptions");

    [TestMethod]
    public async Task RequiresBearerEvenWithLoginCookie()
    {
        await LoginAsync();
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(0, _billing.Requests);
    }

    [TestMethod]
    public async Task OnlyOffersEligibleFamilyProductsAndRejectsInvalidPlansBeforeWriting()
    {
        await LoginAsync();
        var result = await _client.GetFromJsonAsync<JsonElement>("/api/subscription-plans");
        var plan = result.GetProperty("plans").EnumerateArray().Single();
        Assert.AreEqual("monthly", plan.GetProperty("productHandle").GetString());
        Assert.AreEqual(1550, plan.GetProperty("priceInCents").GetInt32());
        Assert.AreEqual("CAD", plan.GetProperty("currency").GetString());
        foreach (var handle in new[] { "", "old", "other", "card", "unknown" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(handle)).StatusCode);
        Assert.AreEqual(0, _billing.CustomerWrites);
        Assert.AreEqual(0, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConcurrentClicksCreateOnceAndReadBackOnlyForTheCaller()
    {
        await LoginAsync();
        Assert.AreEqual(0, (await AccountAsync()).GetArrayLength());
        Assert.AreEqual(0, _billing.CustomerWrites);
        var responses = await Task.WhenAll(SubscribeAsync(), SubscribeAsync(), SubscribeAsync());
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(2, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        foreach (var response in responses)
        {
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            var subscription = result.GetProperty("subscription");
            Assert.AreEqual(78, subscription.GetProperty("id").GetInt32());
            Assert.AreEqual(1400, subscription.GetProperty("plan").GetProperty("priceInCents").GetInt32());
            Assert.AreEqual("active", subscription.GetProperty("state").GetString());
            Assert.AreEqual(7, subscription.GetProperty("nextBillingAt").GetDateTimeOffset().Day);
        }
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
        Assert.AreEqual("demouser@microsoft.com", _billing.Email);
        _billing.State = "past_due";
        var current = (await AccountAsync()).EnumerateArray().Single();
        Assert.AreEqual("past_due", current.GetProperty("state").GetString());
        await LoginAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await AccountAsync()).GetArrayLength());
    }

    [TestMethod]
    public async Task ReadsBackAfterCustomerConflictAndLostEnrollmentResponse()
    {
        await LoginAsync();
        _billing.SimulateLostResponses = true;
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, (await AccountAsync()).GetArrayLength());
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task HidesUpstreamDetailsAndBacksOffOnThrottling()
    {
        await LoginAsync();
        _billing.Throttle = true;
        for (var i = 0; i < 2; i++)
        {
            var response = await _client.GetAsync("/api/subscription-plans");
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private detail"));
        }
        Assert.AreEqual(1, _billing.Requests);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public int Requests;
        public int CustomerWrites;
        public int SubscriptionWrites;
        public string? Email;
        public string State = "active";
        public bool SimulateLostResponses;
        public bool Throttle;
        private string? _reference;
        private string? _customerToken;

        private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(body) };

        private static object Product(string handle, string family = "test-family", bool card = false) => new
        {
            handle, name = "Monthly", product_family = new { handle = family },
            interval = 1, interval_unit = "month", price_in_cents = 1550, require_credit_card = card,
            archived_at = handle == "old" ? "2025-01-01T00:00:00Z" : null
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Requests);
            var uri = request.RequestUri!;
            Assert.IsTrue(uri.AbsoluteUri.StartsWith("https://example.invalid/billing/", StringComparison.Ordinal));
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-only:X")),
                request.Headers.Authorization?.ToString());
            if (Throttle) return Json("private detail", HttpStatusCode.TooManyRequests);

            var customer = new { id = 42, reference = _reference };
            var row = new
            {
                subscription = new
                {
                    id = 78, customer, state = State, product = Product("monthly"),
                    product_price_in_cents = 1400, currency = "CAD", next_assessment_at = "2030-02-07T10:00:00Z"
                }
            };

            if (request.Method == HttpMethod.Get)
            {
                switch (uri.AbsolutePath)
                {
                    case "/billing/site.json":
                        return Json(new { site = new { currency = "CAD", relationship_invoicing_enabled = true } });
                    case "/billing/product_families/handle:test-family/products.json":
                        return Json(new[]
                        {
                            Product("monthly"), Product("old"), Product("other", "foreign"), Product("card", card: true)
                        }.Select(product => new { product }));
                    case "/billing/customers/lookup.json":
                        return _reference != null && uri.Query == "?reference=" + _reference
                            ? Json(new { customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                    case "/billing/customers/42/subscriptions.json":
                        return Json(SubscriptionWrites == 0 ? Array.Empty<object>() : new[] { row });
                }
            }

            Assert.AreEqual(HttpMethod.Post, request.Method);
            var payload = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
            var uniqueness = payload.GetProperty("uniqueness_token").GetString();
            Assert.IsFalse(string.IsNullOrWhiteSpace(uniqueness));
            if (uri.AbsolutePath == "/billing/customers.json")
            {
                Interlocked.Increment(ref CustomerWrites);
                _customerToken = uniqueness;
                var data = payload.GetProperty("customer");
                Email = data.GetProperty("email").GetString();
                _reference = data.GetProperty("reference").GetString();
                await Task.Delay(30, token);
                return SimulateLostResponses ? new HttpResponseMessage(HttpStatusCode.Conflict)
                    : Json(new { customer = new { id = 42, reference = _reference } });
            }

            Assert.AreEqual("/billing/subscriptions.json", uri.AbsolutePath);
            Assert.AreNotEqual(_customerToken, uniqueness);
            var signup = payload.GetProperty("subscription");
            Assert.AreEqual(42, signup.GetProperty("customer_id").GetInt32());
            Assert.AreEqual("monthly", signup.GetProperty("product_handle").GetString());
            Assert.AreEqual("remittance", signup.GetProperty("payment_collection_method").GetString());
            await Task.Delay(30, token);
            Interlocked.Increment(ref SubscriptionWrites);
            if (SimulateLostResponses) throw new HttpRequestException("lost response");
            return Json(row, HttpStatusCode.Created);
        }
    }
}
