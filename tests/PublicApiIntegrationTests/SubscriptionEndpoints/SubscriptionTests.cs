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
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private const string Plans = "/api/subscription-plans";
    private const string Subscribe = "/api/subscriptions";
    private const string Mine = "/api/my-subscriptions";
    private static readonly object Request = new { productHandle = "monthly" };

    private readonly BillingHandler _handler = new();
    private WebApplicationFactory<Program> _app = null!;

    [TestInitialize]
    public void Initialize()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<MaxioOptions>(options =>
                {
                    options.ApiKey = "test-only";
                    options.Subdomain = null;
                    options.BaseUrl = "https://billing.invalid/prefix";
                    options.ProductFamilyHandle = "sample-family";
                });
                services.AddHttpClient(nameof(MaxioClient)).ConfigurePrimaryHttpMessageHandler(() => _handler);
            }));
    }

    [TestCleanup]
    public void Cleanup() => _app.Dispose();

    private async Task<HttpClient> LoginAsync(string username = "demouser@microsoft.com")
    {
        var client = _app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var result = await client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var login = await result.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(login!.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.Token);
        return client;
    }

    [TestMethod]
    public async Task RequiresBearerEvenWithSignInCookie()
    {
        using var client = await LoginAsync();
        client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(Subscribe, Request)).StatusCode);
        Assert.AreEqual(0, _handler.Calls);
    }

    [TestMethod]
    public async Task OnlyAllowsAvailablePlansAndDoesNotAcceptCallerIdentity()
    {
        using var client = await LoginAsync();
        var plans = await client.GetFromJsonAsync<PlansResponse>(Plans);
        Assert.AreEqual(new SubscriptionPlan("monthly", "Monthly", 1250, 1, "month"), plans!.Plans.Single());
        foreach (var handle in new[] { "", " ", "missing", "archived", "card", "outside" })
        {
            var result = await client.PostAsJsonAsync(Subscribe, new { productHandle = handle });
            Assert.AreEqual(HttpStatusCode.BadRequest, result.StatusCode);
        }
        var spoof = await client.PostAsJsonAsync(Subscribe, new { productHandle = "monthly", customerId = 34 });
        Assert.AreEqual(HttpStatusCode.BadRequest, spoof.StatusCode);
        Assert.AreEqual(0, _handler.CustomerPosts);
        Assert.AreEqual(0, _handler.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ConcurrentClicksCreateOneCustomerAndSubscriptionAndReadsAreLiveAndPrivate()
    {
        using var client = await LoginAsync();
        Assert.AreEqual(0, (await client.GetFromJsonAsync<MySubscriptionsResponse>(Mine))!.Subscriptions.Count);
        Assert.AreEqual(0, _handler.CustomerPosts);

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => client.PostAsJsonAsync(Subscribe, Request)));
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(4, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        foreach (var response in responses)
        {
            var enrollment = await response.Content.ReadFromJsonAsync<Enrollment>();
            Assert.AreEqual(response.StatusCode == HttpStatusCode.Created, enrollment!.Created);
            Assert.AreEqual(45L, enrollment.Subscription.Id);
            Assert.AreEqual("active", enrollment.Subscription.State);
            Assert.AreEqual(990L, enrollment.Subscription.Plan.PriceInCents);
            Assert.AreEqual(DateTimeOffset.Parse("2031-01-02T10:00:00Z"), enrollment.Subscription.NextBillingDate);
        }
        Assert.AreEqual(1, _handler.CustomerPosts);
        Assert.AreEqual(1, _handler.SubscriptionPosts);
        _handler.State = "past_due";
        var mine = await client.GetFromJsonAsync<MySubscriptionsResponse>(Mine);
        Assert.AreEqual("past_due", mine!.Subscriptions.Single().State);

        using var other = await LoginAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await other.GetFromJsonAsync<MySubscriptionsResponse>(Mine))!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ReconcilesConcurrentCreatesWithBilling()
    {
        using var client = await LoginAsync();
        _handler.SimulateRace = true;
        var response = await client.PostAsJsonAsync(Subscribe, Request);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var enrollment = await response.Content.ReadFromJsonAsync<Enrollment>();
        Assert.IsFalse(enrollment!.Created);
        Assert.AreEqual(45L, enrollment.Subscription.Id);
    }

    [TestMethod]
    public async Task RetryAfterLostResponseFindsCommittedEnrollmentWithoutAnotherWrite()
    {
        using var client = await LoginAsync();
        _handler.LoseResponse = true;
        var first = await client.PostAsJsonAsync(Subscribe, Request);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        var retry = await client.PostAsJsonAsync(Subscribe, Request);
        Assert.AreEqual(HttpStatusCode.OK, retry.StatusCode);
        Assert.AreEqual(45L, (await retry.Content.ReadFromJsonAsync<Enrollment>())!.Subscription.Id);
        Assert.AreEqual(1, _handler.CustomerPosts);
        Assert.AreEqual(1, _handler.SubscriptionPosts);
    }

    [TestMethod]
    public async Task InconsistentCustomerDataBlocksBothReadsAndNewEnrollments()
    {
        using var client = await LoginAsync();
        (await client.PostAsJsonAsync(Subscribe, Request)).EnsureSuccessStatusCode();
        _handler.Mismatch = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadGateway, (await client.PostAsJsonAsync(Subscribe, Request)).StatusCode);
        Assert.AreEqual(1, _handler.SubscriptionPosts);
    }

    [TestMethod]
    [DataRow(401, 502)]
    [DataRow(429, 503)]
    [DataRow(500, 503)]
    [DataRow(200, 502)]
    public async Task FailsClosedWithoutLeakingProviderDetails(int providerStatus, int expected)
    {
        using var client = await LoginAsync();
        _handler.Failure = (HttpStatusCode)providerStatus;
        var response = await client.PostAsJsonAsync(Subscribe, Request);
        Assert.AreEqual(expected, (int)response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private-details"));
        Assert.AreEqual(0, _handler.CustomerPosts);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public int Calls;
        public int CustomerPosts;
        public int SubscriptionPosts;
        public string State = "active";
        public bool SimulateRace;
        public bool LoseResponse;
        public bool Mismatch;
        public HttpStatusCode? Failure;
        private string? _reference;
        private bool _enrolled;

        private object Customer => new { id = 34, reference = _reference };
        private static object Product(string handle, bool card = false, bool archived = false, string family = "sample-family") =>
            new
            {
                handle, name = "Monthly", price_in_cents = 1250, interval = 1, interval_unit = "month",
                product_family = new { handle = family }, require_credit_card = card,
                archived_at = archived ? "2020-01-01T00:00:00Z" : null
            };

        private object Subscription => new
        {
            subscription = new
            {
                id = 45, state = State, product = Product("monthly"),
                customer = Mismatch ? new { id = 99, reference = "other" } : Customer,
                product_price_in_cents = 990, next_assessment_at = "2031-01-02T10:00:00Z", currency = "EUR"
            }
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            var auth = request.Headers.Authorization!;
            Assert.AreEqual("Basic", auth.Scheme);
            Assert.AreEqual("test-only:X", Encoding.UTF8.GetString(Convert.FromBase64String(auth.Parameter!)));
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            if (Failure.HasValue)
                return new HttpResponseMessage(Failure.Value) { Content = new StringContent("private-details") };

            switch ((request.Method.Method, uri.AbsolutePath))
            {
                case ("GET", "/prefix/product_families/handle:sample-family/products.json"):
                    return Json(new[]
                    {
                        new { product = Product("monthly") }, new { product = Product("card", card: true) },
                        new { product = Product("archived", archived: true) },
                        new { product = Product("outside", family: "other") }
                    });
                case ("GET", "/prefix/customers/lookup.json"):
                    return _reference != null && uri.Query == "?reference=" + _reference
                        ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                case ("POST", "/prefix/customers.json"):
                    Interlocked.Increment(ref CustomerPosts);
                    var body = await ReadPostAsync(request, ct);
                    var customer = body.GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    _reference = customer.GetProperty("reference").GetString();
                    Assert.IsFalse(string.IsNullOrWhiteSpace(_reference));
                    return SimulateRace ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) : Json(new { customer = Customer });
                case ("GET", "/prefix/customers/34/subscriptions.json"):
                    return Json(_enrolled ? new[] { Subscription } : Array.Empty<object>());
                case ("POST", "/prefix/subscriptions.json"):
                    Interlocked.Increment(ref SubscriptionPosts);
                    var subscription = (await ReadPostAsync(request, ct)).GetProperty("subscription");
                    Assert.AreEqual(34, subscription.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("monthly", subscription.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                    _enrolled = true;
                    if (LoseResponse)
                        throw new HttpRequestException();
                    return SimulateRace ? new HttpResponseMessage(HttpStatusCode.Conflict) : Json(Subscription, HttpStatusCode.Created);
                default:
                    throw new AssertFailedException($"Unexpected request {uri}");
            }
        }

        private static async Task<JsonElement> ReadPostAsync(HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(10, ct);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Assert.IsTrue(Guid.TryParse(body.GetProperty("uniqueness_token").GetString(), out _));
            return body;
        }

        private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(body) };
    }
}
