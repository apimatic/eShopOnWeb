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
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private readonly BillingHandler _billing = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Start()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new System.Collections.Generic.Dictionary<string, string?>
                {
                    ["UseOnlyInMemoryDatabase"] = "true",
                    ["Maxio:BaseUrl"] = "https://billing.invalid/prefix",
                    ["Maxio:Subdomain"] = "unused",
                    ["Maxio:ProductFamilyHandle"] = "membership",
                    ["Maxio:ApiKey"] = "fixture"
                }));
            builder.ConfigureTestServices(services => services.AddHttpClient(nameof(MaxioClient))
                .ConfigurePrimaryHttpMessageHandler(() => _billing));
        });
        _client = _app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = false
        });
    }

    [TestCleanup]
    public void Stop()
    {
        _client.Dispose();
        _app.Dispose();
    }

    private async Task AuthenticateAsync(string username = "demouser@microsoft.com")
    {
        var auth = await _client.PostAsJsonAsync("/api/authenticate",
            new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var response = await auth.Content.ReadFromJsonAsync<JsonElement>();
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", response.GetProperty("token").GetString());
    }

    private Task<HttpResponseMessage> SubscribeAsync(string handle = "monthly")
        => _client.PostAsJsonAsync("/api/subscriptions", new { planHandle = handle });

    private async Task<JsonElement> MineAsync()
        => (await _client.GetFromJsonAsync<JsonElement>("/api/my-subscriptions")).GetProperty("subscriptions");

    [TestMethod]
    public async Task RequiresBearerAuthenticationOnEveryRoute()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(0, _billing.Requests);
    }

    [TestMethod]
    public async Task ShowsOnlyAvailablePlansAndRejectsInvalidRequestsBeforeCreatingCustomers()
    {
        await AuthenticateAsync();
        var response = await _client.GetFromJsonAsync<JsonElement>("/api/subscription-plans");
        var plans = response.GetProperty("plans");
        Assert.AreEqual(1, plans.GetArrayLength());
        Assert.AreEqual("monthly", plans[0].GetProperty("handle").GetString());
        Assert.AreEqual(4000, plans[0].GetProperty("priceInCents").GetInt32());
        Assert.AreEqual("CAD", plans[0].GetProperty("currency").GetString());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(" ")).StatusCode);
        var spoof = await _client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "monthly", customerId = 7 });
        Assert.AreEqual(HttpStatusCode.BadRequest, spoof.StatusCode);
        foreach (var handle in new[] { "archived", "wrong-family", "missing", "card" })
            Assert.AreEqual(HttpStatusCode.NotFound, (await SubscribeAsync(handle)).StatusCode);
        Assert.AreEqual(0, _billing.CustomerWrites);
    }

    [TestMethod]
    public async Task IncludesEligiblePlansOnLaterPages()
    {
        await AuthenticateAsync();
        _billing.FullFirstPage = true;
        var response = await _client.GetFromJsonAsync<JsonElement>("/api/subscription-plans");
        var plans = response.GetProperty("plans");
        Assert.AreEqual(201, plans.GetArrayLength());
        Assert.AreEqual("monthly", plans[200].GetProperty("handle").GetString());
    }

    [TestMethod]
    public async Task DoesNotReturnAnEnrollmentForAnotherCustomer()
    {
        await AuthenticateAsync();
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync()).StatusCode);
        _billing.WrongOwner = true;
        var response = await _client.GetAsync("/api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("monthly"));
    }

    [TestMethod]
    public async Task ConcurrentEnrollmentCreatesOneSubscriptionAndAccountReadsLiveStateOnlyForItsOwner()
    {
        await AuthenticateAsync();
        Assert.AreEqual(0, (await MineAsync()).GetArrayLength());
        Assert.AreEqual(0, _billing.CustomerWrites);

        var responses = await Task.WhenAll(SubscribeAsync(), SubscribeAsync(), SubscribeAsync());
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(2, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
        foreach (var response in responses)
        {
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            var subscription = result.GetProperty("subscription");
            Assert.AreEqual(23, subscription.GetProperty("id").GetInt32());
            Assert.AreEqual(3200, subscription.GetProperty("plan").GetProperty("priceInCents").GetInt32());
            Assert.AreEqual("active", subscription.GetProperty("state").GetString());
            Assert.AreEqual(2030, subscription.GetProperty("nextBillingDate").GetDateTimeOffset().Year);
        }

        _billing.State = "past_due";
        var mine = await MineAsync();
        Assert.AreEqual(1, mine.GetArrayLength());
        Assert.AreEqual("past_due", mine[0].GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.SubscriptionWrites);

        await AuthenticateAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await MineAsync()).GetArrayLength());
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Conflict)]
    [DataRow(HttpStatusCode.UnprocessableEntity)]
    [DataRow(HttpStatusCode.GatewayTimeout)]
    public async Task RecoversCommittedWritesByReadingBackFromBilling(HttpStatusCode status)
    {
        await AuthenticateAsync();
        _billing.WriteError = status;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(1, (await MineAsync()).GetArrayLength());
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConflictWithoutEnrollmentDoesNotReportSuccessOrExposeUpstreamDetails()
    {
        await AuthenticateAsync();
        _billing.WriteError = HttpStatusCode.Conflict;
        _billing.CommitSubscription = false;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("sensitive"));
        Assert.AreEqual(0, (await MineAsync()).GetArrayLength());
    }

    [TestMethod]
    public async Task LookupFailureIsNotTreatedAsMissingCustomer()
    {
        await AuthenticateAsync();
        _billing.LookupError = HttpStatusCode.TooManyRequests;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("sensitive"));
        Assert.AreEqual(0, _billing.CustomerWrites);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public int Requests;
        public int CustomerWrites;
        public int SubscriptionWrites;
        public string State = "active";
        public bool CommitSubscription = true;
        public bool FullFirstPage;
        public bool WrongOwner;
        public HttpStatusCode? LookupError;
        public HttpStatusCode? WriteError;
        private string? _reference;
        private bool _enrolled;

        private static object Product(string handle, string family = "membership", bool card = false,
            string? archived = null) => new
        {
            handle, name = "Monthly", price_in_cents = 4000, interval = 1, interval_unit = "month",
            product_family = new { handle = family }, require_credit_card = card, archived_at = archived
        };

        private object Customer => new { id = 7, reference = _reference };

        private object Subscription => new
        {
            subscription = new
            {
                id = 23, customer = WrongOwner ? new { id = 8 } : Customer, product = Product("monthly"), state = State,
                product_price_in_cents = 3200, currency = "CAD", next_assessment_at = "2030-01-01T00:00:00Z"
            }
        };

        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK)
            => new(status) { Content = JsonContent.Create(value) };

        private HttpResponseMessage Write(object value) => WriteError.HasValue
            ? Json(new { errors = new[] { "sensitive" } }, WriteError.Value)
            : Json(value, HttpStatusCode.Created);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Requests);
            Assert.IsTrue(request.RequestUri!.AbsoluteUri.StartsWith("https://billing.invalid/prefix/"));
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            Assert.IsTrue(request.Headers.Authorization?.Parameter ==
                Convert.ToBase64String(Encoding.UTF8.GetBytes("fixture:x")));

            var path = request.RequestUri.AbsolutePath;
            if (request.Method == HttpMethod.Get)
            {
                switch (path)
                {
                    case "/prefix/site.json":
                        return Json(new { site = new { currency = "CAD", relationship_invoicing_enabled = true } });
                    case "/prefix/product_families/handle:membership/products.json":
                        if (FullFirstPage && request.RequestUri.Query == "?page=1&per_page=200")
                            return Json(Enumerable.Range(1, 200).Select(i => new { product = Product($"plan-{i}") }));
                        if (FullFirstPage)
                            Assert.AreEqual("?page=2&per_page=200", request.RequestUri.Query);
                        return Json(new[]
                        {
                            new { product = Product("monthly") },
                            new { product = Product("wrong-family", "other") },
                            new { product = Product("archived", archived: "2025-01-01T00:00:00Z") },
                            new { product = Product("card", card: true) }
                        });
                    case "/prefix/customers/lookup.json":
                        if (LookupError.HasValue)
                            return Json(new { errors = "sensitive" }, LookupError.Value);
                        return _reference != null && request.RequestUri.Query == "?reference=" + _reference
                            ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                    case "/prefix/customers/7/subscriptions.json":
                        return Json(_enrolled ? new[] { Subscription } : Array.Empty<object>());
                }
            }

            Assert.AreEqual(HttpMethod.Post, request.Method);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: token);
            Assert.IsFalse(string.IsNullOrEmpty(body.GetProperty("uniqueness_token").GetString()));
            if (path == "/prefix/customers.json")
            {
                Interlocked.Increment(ref CustomerWrites);
                var customer = body.GetProperty("customer");
                Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                _reference = customer.GetProperty("reference").GetString();
                return Write(new { customer = Customer });
            }

            Assert.AreEqual("/prefix/subscriptions.json", path);
            var enrollment = body.GetProperty("subscription");
            Assert.AreEqual(7, enrollment.GetProperty("customer_id").GetInt32());
            Assert.AreEqual("monthly", enrollment.GetProperty("product_handle").GetString());
            Assert.AreEqual("remittance", enrollment.GetProperty("payment_collection_method").GetString());
            Interlocked.Increment(ref SubscriptionWrites);
            await Task.Delay(25, token);
            _enrolled = CommitSubscription;
            return Write(Subscription);
        }
    }
}
