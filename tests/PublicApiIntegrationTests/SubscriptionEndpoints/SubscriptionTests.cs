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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private const string Plans = "/api/subscription-plans";
    private const string Mine = "/api/my-subscriptions";
    private const string Subscribe = "/api/subscriptions";
    private readonly BillingHandler _billing = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public async Task Initialize()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new System.Collections.Generic.Dictionary<string, string?>
            {
                ["Maxio:ApiKey"] = "placeholder",
                ["Maxio:BaseUrl"] = "https://billing.invalid/prefix",
                ["Maxio:Subdomain"] = "ignored",
                ["Maxio:ProductFamilyHandle"] = "another-family"
            }));
            builder.ConfigureTestServices(services => services.AddHttpClient(nameof(MaxioClient))
                .ConfigurePrimaryHttpMessageHandler(() => _billing));
        });
        _client = ProgramTest.CreateClient(_app);
        await LoginAsync("demouser@microsoft.com");
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client.Dispose();
        _app.Dispose();
    }

    private async Task LoginAsync(string username)
    {
        var result = await _client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var token = (await result.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    [TestMethod]
    public async Task CookieAloneCannotAccessAnyRoute()
    {
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.PostAsJsonAsync(Subscribe, new { productHandle = "gold" })).StatusCode);
        Assert.AreEqual(0, _billing.Requests);
    }

    [TestMethod]
    public async Task OnlyOffersConfiguredPlansAndRejectsInvalidInputBeforeWriting()
    {
        var plans = (await _client.GetFromJsonAsync<PlanList>(Plans))!.Plans;
        Assert.AreEqual(new SubscriptionPlan("gold", "Gold", 2400, "EUR", 2, "month"), plans.Single());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync(Subscribe, new { productHandle = " " })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync(Subscribe, new { productHandle = "gold", customerId = 89 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await _client.PostAsJsonAsync(Subscribe, new { productHandle = "retired" })).StatusCode);
        Assert.AreEqual(0, _billing.Customers);
        Assert.AreEqual(0, _billing.Enrollments);
    }

    [TestMethod]
    public async Task ConcurrentEnrollmentAndReplayReturnOneSubscriptionAndLiveAccountState()
    {
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<Account>(Mine))!.Subscriptions.Length);
        Assert.AreEqual(0, _billing.Customers);
        var results = await Task.WhenAll(SignUpAsync(), SignUpAsync());
        Assert.AreEqual(results[0], results[1]);
        Assert.AreEqual(results[0], await SignUpAsync());
        Assert.AreEqual(1, _billing.Customers);
        Assert.AreEqual(1, _billing.Enrollments);
        Assert.AreEqual(2200L, results[0].Plan.PriceInCents);
        Assert.AreEqual(DateTimeOffset.Parse("2030-02-01T11:00:00Z"), results[0].NextBillingAt);
        _billing.State = "past_due";
        var mine = (await _client.GetFromJsonAsync<Account>(Mine))!.Subscriptions.Single();
        Assert.AreEqual(results[0] with { State = "past_due" }, mine);
        await LoginAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<Account>(Mine))!.Subscriptions.Length);
    }

    [TestMethod]
    public async Task ReconcilesCustomerConflictAndLostSignupResponseWithoutReposting()
    {
        _billing.LoseResponses = true;
        Assert.AreEqual(76L, (await SignUpAsync()).Id);
        Assert.AreEqual(1, _billing.Customers);
        Assert.AreEqual(1, _billing.Enrollments);
    }

    [TestMethod]
    public async Task RateLimitPausesOtherRequestsAndDoesNotLeakProviderResponse()
    {
        _billing.RateLimited = true;
        var result = await _client.GetAsync(Plans);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, result.StatusCode);
        Assert.IsFalse((await result.Content.ReadAsStringAsync()).Contains("private details"));
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await _client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(1, _billing.Requests);
    }

    private async Task<Subscription> SignUpAsync()
    {
        var response = await _client.PostAsJsonAsync(Subscribe, new { productHandle = "gold" });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<Signup>())!.Subscription;
    }

    private record PlanList(SubscriptionPlan[] Plans);
    private record Signup(Subscription Subscription);
    private record Account(Subscription[] Subscriptions);

    private sealed class BillingHandler : HttpMessageHandler
    {
        public int Requests, Customers, Enrollments;
        public bool LoseResponses, RateLimited;
        public string State = "active";
        private string? _reference;
        private string? _customerToken;
        private static readonly object Product = new
        {
            handle = "gold", name = "Gold", price_in_cents = 2400, interval = 2, interval_unit = "month",
            product_family = new { handle = "another-family" }
        };
        private object Customer => new { id = 89, reference = _reference };
        private object Enrollment => new
        {
            subscription = new
            {
                id = 76, state = State, product = Product, customer = Customer, currency = "EUR",
                product_price_in_cents = 2200, current_period_ends_at = "2030-02-01T11:00:00Z"
            }
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("placeholder:X")), request.Headers.Authorization!.ToString());
            if (RateLimited) return new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("private details") };
            if (request.Method == HttpMethod.Get)
            {
                switch (uri.AbsolutePath)
                {
                    case "/prefix/site.json": return Json(new { site = new { currency = "EUR" } });
                    case "/prefix/product_families/handle:another-family/products.json":
                        return Json(new object[]
                        {
                            new { product = Product },
                            new { product = new { handle = "retired", archived_at = "2020-01-01T00:00:00Z", product_family = new { handle = "another-family" } } }
                        });
                    case "/prefix/customers/lookup.json":
                        return _reference != null && uri.Query == "?reference=" + _reference
                            ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                    case "/prefix/customers/89/subscriptions.json":
                        return Json(Enrollments == 0 ? Array.Empty<object>() : new[] { Enrollment });
                }
            }
            Assert.AreEqual(HttpMethod.Post, request.Method);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            var token = body.GetProperty("uniqueness_token").GetString();
            Assert.IsFalse(string.IsNullOrWhiteSpace(token));
            if (uri.AbsolutePath == "/prefix/customers.json")
            {
                Interlocked.Increment(ref Customers);
                _customerToken = token;
                var customer = body.GetProperty("customer");
                Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                _reference = customer.GetProperty("reference").GetString();
                Assert.IsTrue(Guid.TryParse(_reference, out _));
                return LoseResponses ? new HttpResponseMessage(HttpStatusCode.Conflict) : Json(new { customer = Customer });
            }
            Assert.AreEqual("/prefix/subscriptions.json", uri.AbsolutePath);
            Assert.AreNotEqual(_customerToken, token);
            var subscription = body.GetProperty("subscription");
            Assert.AreEqual(89, subscription.GetProperty("customer_id").GetInt32());
            Assert.AreEqual("gold", subscription.GetProperty("product_handle").GetString());
            Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
            Interlocked.Increment(ref Enrollments);
            if (LoseResponses) throw new HttpRequestException();
            return Json(Enrollment);
        }

        private static HttpResponseMessage Json(object result) => new(HttpStatusCode.OK) { Content = JsonContent.Create(result) };
    }
}
