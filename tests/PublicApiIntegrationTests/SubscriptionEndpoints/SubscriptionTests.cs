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
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private readonly BillingHandler _billing = new();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _api = null!;

    [TestInitialize]
    public void Initialize()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder
            .UseSetting("Maxio:BaseUrl", "https://billing.invalid/prefix")
            .UseSetting("Maxio:ProductFamilyHandle", "sample-family")
            .UseSetting("Maxio:ApiKey", _billing.Key)
            .ConfigureServices(services => services.AddHttpClient(nameof(MaxioClient))
                .ConfigurePrimaryHttpMessageHandler(() => _billing)));
        _api = ProgramTest.CreateHttpsClient(_factory);
    }

    [TestCleanup]
    public void Cleanup()
    {
        _api.Dispose();
        _factory.Dispose();
    }

    private async Task LoginAsync(string username = "demouser@microsoft.com")
    {
        var result = await _api.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var json = await result.Content.ReadFromJsonAsync<JsonElement>();
        _api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", json.GetProperty("token").GetString());
    }

    private Task<HttpResponseMessage> SubscribeAsync(string handle = "starter") =>
        _api.PostAsJsonAsync("/api/subscriptions", new { productHandle = handle });

    [TestMethod]
    public async Task RequiresBearerAndValidPlanBeforeWriting()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _api.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _api.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, _billing.Calls);
        await LoginAsync();
        Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(" ")).StatusCode);
        var spoof = await _api.PostAsJsonAsync("/api/subscriptions", new { productHandle = "starter", customerId = 8 });
        Assert.AreEqual(HttpStatusCode.BadRequest, spoof.StatusCode);
        var plans = await _api.GetFromJsonAsync<JsonElement>("/api/subscription-plans");
        var onlyPlan = plans.GetProperty("plans").EnumerateArray().Single();
        Assert.AreEqual("starter", onlyPlan.GetProperty("handle").GetString());
        Assert.AreEqual(1234, onlyPlan.GetProperty("priceInCents").GetInt32());
        foreach (var handle in new[] { "archived", "other-family", "card-only", "unknown" })
            Assert.AreEqual(HttpStatusCode.NotFound, (await SubscribeAsync(handle)).StatusCode);
        Assert.AreEqual(0, _billing.CustomerWrites);
    }

    [TestMethod]
    public async Task ConcurrentSignupCreatesOnceAndAccountReadsCurrentStateForOwnerOnly()
    {
        await LoginAsync();
        var results = await Task.WhenAll(SubscribeAsync(), SubscribeAsync());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, results.Select(r => r.StatusCode).ToArray());
        foreach (var result in results)
        {
            var response = await result.Content.ReadFromJsonAsync<JsonElement>();
            var sub = response.GetProperty("subscription");
            Assert.AreEqual(71, sub.GetProperty("id").GetInt32());
            Assert.AreEqual(999, sub.GetProperty("plan").GetProperty("priceInCents").GetInt32());
            Assert.AreEqual("active", sub.GetProperty("state").GetString());
            Assert.AreEqual(7, sub.GetProperty("nextBillingAt").GetDateTimeOffset().Day);
        }
        _billing.State = "past_due";
        var mine = await _api.GetFromJsonAsync<JsonElement>("/api/my-subscriptions");
        Assert.AreEqual("past_due", mine.GetProperty("subscriptions").EnumerateArray().Single().GetProperty("state").GetString());
        await LoginAsync("admin@microsoft.com");
        var other = await _api.GetFromJsonAsync<JsonElement>("/api/my-subscriptions");
        Assert.AreEqual(0, other.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ReconcilesCustomerRaceAndLostSubscriptionResponseWithoutReposting()
    {
        await LoginAsync();
        _billing.LoseResponses = true;
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task UnconfirmedConflictDoesNotReportSuccessOrChangeRetryToken()
    {
        await LoginAsync();
        _billing.SubscriptionConflict = true;
        Assert.AreEqual(HttpStatusCode.Conflict, (await SubscribeAsync()).StatusCode);
        var originalToken = _billing.SubscriptionToken;
        Assert.AreEqual(1, _billing.SubscriptionWrites);
        _billing.SubscriptionConflict = false;
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(originalToken, _billing.SubscriptionToken);
        Assert.AreEqual(1, _billing.CustomerWrites);
    }

    [TestMethod]
    public async Task FailsClosedAndBacksOffWithoutExposingProviderErrors()
    {
        await LoginAsync();
        _billing.Failure = HttpStatusCode.Unauthorized;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private provider details"));
        _billing.Failure = HttpStatusCode.TooManyRequests;
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(2, _billing.Calls);
    }

    // Replace only the HTTP transport. Auth, configuration, JSON, and enrollment logic are real.
    private sealed class BillingHandler : HttpMessageHandler
    {
        public string Key { get; } = Guid.NewGuid().ToString();
        public int Calls, CustomerWrites, SubscriptionWrites;
        public bool LoseResponses;
        public bool SubscriptionConflict;
        public string? SubscriptionToken;
        private bool _enrolled;
        public string State = "active";
        public HttpStatusCode? Failure;
        private string? _reference;
        private const string Root = "/prefix/";
        private static readonly object Product = new { handle = "starter", name = "Starter", price_in_cents = 1234, interval = 1, interval_unit = "month", product_family = new { handle = "sample-family" } };
        private object Customer => new { id = 8, reference = _reference };
        private object Subscription => new
        {
            subscription = new { id = 71, customer = Customer, product = Product, product_price_in_cents = 999, state = State,
                next_assessment_at = "2028-04-07T10:00:00Z", current_period_ends_at = "2028-04-01T10:00:00Z" }
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(Key + ":X")), request.Headers.Authorization?.ToString());
            if (Failure.HasValue) return new HttpResponseMessage(Failure.Value) { Content = new StringContent("private provider details") };
            if (request.Method == HttpMethod.Get)
            {
                switch (uri.AbsolutePath)
                {
                    case Root + "product_families/handle:sample-family/products.json":
                        return Json(new object[] { new { product = Product },
                            new { product = new { handle = "archived", archived_at = "2024-06-01T00:00:00Z" } },
                            new { product = new { handle = "other-family", product_family = new { handle = "another" } } },
                            new { product = new { handle = "card-only", require_credit_card = true } } });
                    case Root + "customers/lookup.json":
                        return _reference != null && uri.Query == "?reference=" + _reference
                            ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                    case Root + "customers/8/subscriptions.json":
                        return Json(_enrolled ? new[] { Subscription } : Array.Empty<object>());
                }
            }
            Assert.AreEqual(HttpMethod.Post, request.Method);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            Assert.IsFalse(string.IsNullOrEmpty(body.GetProperty("uniqueness_token").GetString()));
            if (uri.AbsolutePath == Root + "customers.json")
            {
                Interlocked.Increment(ref CustomerWrites);
                var customer = body.GetProperty("customer");
                Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                _reference = customer.GetProperty("reference").GetString();
                return LoseResponses ? new HttpResponseMessage(HttpStatusCode.Conflict) : Json(new { customer = Customer });
            }
            Assert.AreEqual(Root + "subscriptions.json", uri.AbsolutePath);
            var subscription = body.GetProperty("subscription");
            Assert.AreEqual(8, subscription.GetProperty("customer_id").GetInt32());
            Assert.AreEqual("starter", subscription.GetProperty("product_handle").GetString());
            await Task.Delay(30, cancellationToken);
            Interlocked.Increment(ref SubscriptionWrites);
            SubscriptionToken = body.GetProperty("uniqueness_token").GetString();
            if (SubscriptionConflict) return new HttpResponseMessage(HttpStatusCode.Conflict);
            _enrolled = true;
            if (LoseResponses) throw new TaskCanceledException();
            return Json(Subscription, HttpStatusCode.Created);
        }

        private static HttpResponseMessage Json(object value, HttpStatusCode code = HttpStatusCode.OK) =>
            new(code) { Content = JsonContent.Create(value) };
    }
}
