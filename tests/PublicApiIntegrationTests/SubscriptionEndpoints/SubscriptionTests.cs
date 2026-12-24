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
    private readonly BillingHandler _maxio = new();
    private WebApplicationFactory<Program> _app = null!;

    [TestInitialize]
    public void Start()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<MaxioOptions>(options =>
            {
                options.ApiKey = "fake-key";
                options.Subdomain = "unused";
                options.ProductFamilyHandle = "test-family";
                options.BaseUrl = "https://billing.invalid/prefix";
            });
            services.AddHttpClient(nameof(MaxioClient)).ConfigurePrimaryHttpMessageHandler(() => _maxio);
        }));
    }

    [TestCleanup]
    public void Stop() => _app.Dispose();

    private async Task<HttpClient> LoginAsync(string username = "demouser@microsoft.com")
    {
        var client = _app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = false
        });
        var login = await client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task RequiresBearerForAllThreeRoutesEvenWithLoginCookie()
    {
        using var client = _app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
        await client.PostAsJsonAsync("/api/authenticate", new { username = "demouser@microsoft.com", password = AuthorizationConstants.DEFAULT_PASSWORD });
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(Subscribe, new { planHandle = "monthly" })).StatusCode);
        Assert.AreEqual(0, _maxio.Requests);
    }

    [TestMethod]
    public async Task ListsOnlyAvailableFamilyPlansAndValidatesBeforeWriting()
    {
        using var client = await LoginAsync();
        var plans = await client.GetFromJsonAsync<ListPlansResponse>(Plans);
        var plan = plans!.Plans.Single();
        Assert.AreEqual("monthly", plan.Handle);
        Assert.AreEqual(12345L, plan.PriceInCents);
        Assert.AreEqual("CAD", plan.Currency);
        Assert.AreEqual("month", plan.IntervalUnit);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Subscribe, new { planHandle = " " })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Subscribe, new { planHandle = "monthly", customerId = 123 })).StatusCode);
        foreach (var planHandle in new[] { "retired", "card-only", "other-family", "missing" })
            Assert.AreEqual(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(Subscribe, new { planHandle })).StatusCode);
        Assert.AreEqual(0, _maxio.CustomerPosts);
        Assert.AreEqual(0, _maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task DoubleClickCreatesOneCustomerAndSubscriptionAndReadsCurrentStateOnlyForOwner()
    {
        using var client = await LoginAsync();
        Assert.AreEqual(0, (await client.GetFromJsonAsync<MySubscriptionsResponse>(Mine))!.Subscriptions.Count);
        Assert.AreEqual(0, _maxio.CustomerPosts);
        var body = new { planHandle = "monthly" };
        var results = await Task.WhenAll(client.PostAsJsonAsync(Subscribe, body), client.PostAsJsonAsync(Subscribe, body));
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, results.Select(r => r.StatusCode).ToArray());
        foreach (var result in results)
        {
            var row = (await result.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
            Assert.AreEqual(789L, row.GetProperty("id").GetInt64());
            Assert.AreEqual("active", row.GetProperty("state").GetString());
            Assert.AreEqual("monthly", row.GetProperty("plan").GetProperty("handle").GetString());
            Assert.AreEqual(BillingHandler.NextAssessment, row.GetProperty("nextBillingDate").GetDateTimeOffset());
        }
        _maxio.State = "past_due";
        var mine = await client.GetFromJsonAsync<MySubscriptionsResponse>(Mine);
        Assert.AreEqual("past_due", mine!.Subscriptions.Single().State);
        Assert.AreEqual(HttpStatusCode.OK, (await client.PostAsJsonAsync(Subscribe, body)).StatusCode);
        using var other = await LoginAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await other.GetFromJsonAsync<MySubscriptionsResponse>(Mine))!.Subscriptions.Count);
        Assert.AreEqual(1, _maxio.CustomerPosts);
        Assert.AreEqual(1, _maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ReconcilesConcurrentMaxioWritersByReference()
    {
        using var client = await LoginAsync();
        _maxio.Conflict = true;
        var result = await client.PostAsJsonAsync(Subscribe, new { planHandle = "monthly" });
        Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
        Assert.AreEqual(1, _maxio.CustomerPosts);
        Assert.AreEqual(1, _maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task RejectedSignupDoesNotLeakProviderTextOrDuplicateCustomerOnRetry()
    {
        using var client = await LoginAsync();
        _maxio.RejectSubscription = true;
        var result = await client.PostAsJsonAsync(Subscribe, new { planHandle = "monthly" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, result.StatusCode);
        Assert.IsFalse((await result.Content.ReadAsStringAsync()).Contains("private details"));
        _maxio.RejectSubscription = false;
        Assert.AreEqual(HttpStatusCode.Created, (await client.PostAsJsonAsync(Subscribe, new { planHandle = "monthly" })).StatusCode);
        Assert.AreEqual(1, _maxio.CustomerPosts);
    }

    [TestMethod]
    public async Task FailedCustomerLookupNeverTriggersCustomerCreation()
    {
        using var client = await LoginAsync();
        _maxio.LookupUnavailable = true;
        var result = await client.PostAsJsonAsync(Subscribe, new { planHandle = "monthly" });
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, result.StatusCode);
        Assert.AreEqual(0, _maxio.CustomerPosts);
    }

    [TestMethod]
    public async Task LostCreateResponseIsRecoveredOnRetryWithoutReposting()
    {
        using var client = await LoginAsync();
        _maxio.LoseCreateResponse = true;
        var body = new { planHandle = "monthly" };
        Assert.AreEqual(HttpStatusCode.GatewayTimeout, (await client.PostAsJsonAsync(Subscribe, body)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await client.PostAsJsonAsync(Subscribe, body)).StatusCode);
        Assert.AreEqual(1, _maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task RejectsMismatchedSubscriptionOwner()
    {
        using var client = await LoginAsync();
        _maxio.WrongOwner = true;
        var result = await client.PostAsJsonAsync(Subscribe, new { planHandle = "monthly" });
        Assert.AreEqual(HttpStatusCode.BadGateway, result.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadGateway, (await client.GetAsync(Mine)).StatusCode);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public static readonly DateTimeOffset NextAssessment = DateTimeOffset.Parse("2031-02-03T01:02:03-05:00");
        public int Requests, CustomerPosts, SubscriptionPosts;
        public bool RejectSubscription, Conflict, LookupUnavailable, LoseCreateResponse, WrongOwner;
        public string State = "active";
        private string? _reference;
        private string? _subscriptionReference;
        private bool _enrolled;
        private object Customer => new { id = 456, reference = _reference };
        private static readonly object Product = new { handle = "monthly", name = "Monthly", price_in_cents = 12345, interval = 1, interval_unit = "month", product_family = new { handle = "test-family" } };
        private object Row => new
        {
            subscription = new
            {
                id = 789, state = State, product = Product, currency = "CAD",
                customer = WrongOwner ? new { id = 123, reference = "elsewhere" } : Customer,
                next_assessment_at = NextAssessment, current_period_ends_at = NextAssessment.AddDays(20)
            }
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("fake-key:x")), request.Headers.Authorization!.ToString());
            Assert.AreEqual("https://billing.invalid", request.RequestUri!.GetLeftPart(UriPartial.Authority));
            var path = request.RequestUri.AbsolutePath;
            if (request.Method == HttpMethod.Get)
            {
                switch (path)
                {
                    case "/prefix/site.json": return Json(new { site = new { currency = "CAD" } });
                    case "/prefix/product_families/handle:test-family/products.json":
                        if (request.RequestUri.Query == "?page=1&per_page=100")
                            return Json(Enumerable.Repeat(new { product = new { handle = "hidden", require_credit_card = true } }, 100));
                        Assert.AreEqual("?page=2&per_page=100", request.RequestUri.Query);
                        return Json(new object[]
                        {
                            new { product = Product },
                            new { product = new { handle = "retired", archived_at = NextAssessment } },
                            new { product = new { handle = "card-only", require_credit_card = true } },
                            new { product = new { handle = "other-family", product_family = new { handle = "elsewhere" } } }
                        });
                    case "/prefix/customers/lookup.json":
                        if (LookupUnavailable) return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                        return _reference != null && request.RequestUri.Query == "?reference=" + _reference
                            ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                    case "/prefix/customers/456/subscriptions.json": return Json(_enrolled ? new[] { Row } : Array.Empty<object>());
                }
            }
            Assert.AreEqual(HttpMethod.Post, request.Method);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            await Task.Delay(20, ct);
            if (path == "/prefix/customers.json")
            {
                Interlocked.Increment(ref CustomerPosts);
                var customer = body.GetProperty("customer");
                Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                Assert.IsFalse(string.IsNullOrEmpty(customer.GetProperty("first_name").GetString()));
                Assert.IsFalse(string.IsNullOrEmpty(customer.GetProperty("last_name").GetString()));
                _reference = customer.GetProperty("reference").GetString();
                Assert.IsFalse(string.IsNullOrEmpty(_reference));
                return Conflict ? Json(new { errors = new { customer = "taken" } }, 422) : Json(new { customer = Customer });
            }
            Assert.AreEqual("/prefix/subscriptions.json", path);
            Interlocked.Increment(ref SubscriptionPosts);
            var sub = body.GetProperty("subscription");
            Assert.AreEqual(456, sub.GetProperty("customer_id").GetInt32());
            Assert.AreEqual("monthly", sub.GetProperty("product_handle").GetString());
            Assert.AreEqual("remittance", sub.GetProperty("payment_collection_method").GetString());
            var reference = sub.GetProperty("reference").GetString();
            Assert.IsFalse(string.IsNullOrEmpty(reference));
            _subscriptionReference ??= reference;
            Assert.AreEqual(_subscriptionReference, reference);
            _enrolled = !RejectSubscription;
            if (LoseCreateResponse) throw new TaskCanceledException();
            return Conflict || RejectSubscription ? Json(new { errors = new[] { "private details" } }, 422) : Json(Row, 201);
        }

        private static HttpResponseMessage Json(object body, int status = 200) =>
            new((HttpStatusCode)status) { Content = JsonContent.Create(body) };
    }
}
