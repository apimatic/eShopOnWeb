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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private const string Plans = "/api/subscription-plans";
    private const string Subscribe = "/api/subscriptions";
    private const string Mine = "/api/my-subscriptions";
    private static readonly object Selection = new { productHandle = "annual" };
    private readonly BillingHandler _provider = new();
    private WebApplicationFactory<Program> _app = null!;

    [TestInitialize]
    public void Initialize()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(host => host.ConfigureTestServices(services =>
        {
            services.PostConfigure<MaxioOptions>(settings =>
            {
                settings.ApiKey = _provider.Key;
                settings.Subdomain = null;
                settings.BaseUrl = "https://billing.invalid/prefix";
                settings.ProductFamilyHandle = "sample-family";
            });
            services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => _provider);
        }));
    }

    [TestCleanup]
    public void Cleanup() => _app.Dispose();

    [TestMethod]
    public async Task RequiresBearerTokenEvenAfterCookieSignIn()
    {
        using var client = await SignInAsync();
        client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(Subscribe, Selection)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(0, _provider.Requests);
    }

    [TestMethod]
    public async Task OnlyOffersEligiblePlansAndRejectsForgedInputsBeforeWriting()
    {
        using var client = await SignInAsync();
        var plans = (await client.GetFromJsonAsync<JsonElement>(Plans)).GetProperty("plans");
        Assert.AreEqual(1, plans.GetArrayLength());
        Assert.AreEqual("annual", plans[0].GetProperty("handle").GetString());
        Assert.AreEqual(12345L, plans[0].GetProperty("priceInCents").GetInt64());
        Assert.AreEqual(12, plans[0].GetProperty("interval").GetInt32());
        foreach (var handle in new[] { "retired", "unrelated", "card-only", "missing" })
        {
            var result = await client.PostAsJsonAsync(Subscribe, new { productHandle = handle });
            Assert.AreEqual(HttpStatusCode.NotFound, result.StatusCode);
        }
        var forged = await client.PostAsJsonAsync(Subscribe, new { productHandle = "annual", customerId = 1 });
        Assert.AreEqual(HttpStatusCode.BadRequest, forged.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(Subscribe, new { productHandle = " " })).StatusCode);
        Assert.AreEqual(0, _provider.CustomerWrites);
        Assert.AreEqual(0, _provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task DoubleClickAndReplayReturnOneSubscriptionAndAccountReadsLiveState()
    {
        using var client = await SignInAsync();
        var empty = await ReadMineAsync(client);
        Assert.AreEqual(0, empty.GetArrayLength());
        Assert.AreEqual(0, _provider.CustomerWrites);
        var results = await Task.WhenAll(client.PostAsJsonAsync(Subscribe, Selection), client.PostAsJsonAsync(Subscribe, Selection));
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, results.Select(r => r.StatusCode).ToArray());
        foreach (var result in results)
        {
            var subscription = (await result.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
            Assert.AreEqual(537L, subscription.GetProperty("id").GetInt64());
            Assert.AreEqual("active", subscription.GetProperty("state").GetString());
            Assert.AreEqual("EUR", subscription.GetProperty("currency").GetString());
            Assert.AreEqual(12345L, subscription.GetProperty("plan").GetProperty("priceInCents").GetInt64());
            Assert.AreEqual(DateTimeOffset.Parse("2031-03-14T10:00:00+03:00"), subscription.GetProperty("nextBillingDate").GetDateTimeOffset());
            Assert.IsFalse(subscription.TryGetProperty("customer", out _));
        }
        Assert.AreEqual(HttpStatusCode.OK, (await client.PostAsJsonAsync(Subscribe, Selection)).StatusCode);
        Assert.AreEqual(1, _provider.CustomerWrites);
        Assert.AreEqual(1, _provider.SubscriptionWrites);

        _provider.State = "past_due";
        var mine = await ReadMineAsync(client);
        Assert.AreEqual(1, mine.GetArrayLength());
        Assert.AreEqual("past_due", mine[0].GetProperty("state").GetString());
        using var other = await SignInAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await ReadMineAsync(other)).GetArrayLength());
    }

    [TestMethod]
    public async Task ReconcilesDuplicateCustomerAndLostSubscriptionResponseWithoutRetryingWrites()
    {
        _provider.LoseResponses = true;
        using var client = await SignInAsync();
        var response = await client.PostAsJsonAsync(Subscribe, Selection);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(1, (await ReadMineAsync(client)).GetArrayLength());
        Assert.AreEqual(1, _provider.CustomerWrites);
        Assert.AreEqual(1, _provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task RejectedEnrollmentLeaksNoErrorsAndRetryReusesCustomer()
    {
        using var client = await SignInAsync();
        _provider.RejectSubscription = true;
        var response = await client.PostAsJsonAsync(Subscribe, Selection);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains(_provider.Key));
        Assert.AreEqual(0, (await ReadMineAsync(client)).GetArrayLength());

        _provider.RejectSubscription = false;
        Assert.AreEqual(HttpStatusCode.Created, (await client.PostAsJsonAsync(Subscribe, Selection)).StatusCode);
        Assert.AreEqual(1, _provider.CustomerWrites);
    }

    [DataTestMethod]
    [DataRow(401, 502)]
    [DataRow(429, 503)]
    [DataRow(500, 502)]
    [DataRow(200, 502)]
    public async Task BadLookupIsNotAnAbsentCustomerOrALeak(int upstreamStatus, int expected)
    {
        _provider.LookupError = (HttpStatusCode)upstreamStatus;
        using var client = await SignInAsync();
        var response = await client.PostAsJsonAsync(Subscribe, Selection);
        Assert.AreEqual(expected, (int)response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains(_provider.Key));
        Assert.AreEqual(0, _provider.CustomerWrites);
    }

    private async Task<HttpClient> SignInAsync(string username = "demouser@microsoft.com")
    {
        var client = ProgramTest.CreateHttpsClient(_app);
        var auth = await client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var token = (await auth.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> ReadMineAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<JsonElement>(Mine)).GetProperty("subscriptions");

    private sealed class BillingHandler : HttpMessageHandler
    {
        public readonly string Key = Guid.NewGuid().ToString();
        public string State = "active";
        public int Requests, CustomerWrites, SubscriptionWrites;
        public HttpStatusCode? LookupError;
        public bool LoseResponses, RejectSubscription;
        private string? _reference;
        private object Customer => new { id = 42, reference = _reference };
        private static object Product => new
        {
            handle = "annual", name = "Annual", price_in_cents = 12345, interval = 12, interval_unit = "month",
            product_family = new { handle = "sample-family" }
        };
        private object Subscription => new
        {
            subscription = new
            {
                id = 537, state = State, product = Product, customer = Customer, currency = "EUR",
                next_assessment_at = "2031-03-14T10:00:00+03:00"
            }
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(Key + ":x")), request.Headers.Authorization?.ToString());
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            switch (request.Method.Method + " " + uri.AbsolutePath)
            {
                case "GET /prefix/product_families/handle:sample-family/products.json":
                    // Exercise a full first page before the available plan.
                    if (uri.Query.Contains("page=1&"))
                        return Json(Enumerable.Repeat(new { product = new { handle = "retired", archived_at = "2020-01-01T00:00:00Z" } }, 200));
                    Assert.IsTrue(uri.Query.Contains("page=2&"));
                    return Json(new object[] {
                        new { product = Product },
                        new { product = new { handle = "unrelated", product_family = new { handle = "another" } } },
                        new { product = new { handle = "card-only", require_credit_card = true } }
                    });
                case "GET /prefix/customers/lookup.json":
                    if (LookupError.HasValue) return Json(new { errors = new[] { Key } }, LookupError.Value);
                    if (_reference == null || uri.Query != "?reference=" + _reference) return new HttpResponseMessage(HttpStatusCode.NotFound);
                    return Json(new { customer = Customer });
                case "POST /prefix/customers.json":
                    Interlocked.Increment(ref CustomerWrites);
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    Assert.IsFalse(string.IsNullOrWhiteSpace(customer.GetProperty("first_name").GetString()));
                    Assert.IsFalse(string.IsNullOrWhiteSpace(customer.GetProperty("last_name").GetString()));
                    await Task.Delay(30, ct);
                    _reference = customer.GetProperty("reference").GetString();
                    if (LoseResponses) return Json(new { errors = new { customer = "Reference taken" } }, HttpStatusCode.UnprocessableEntity);
                    return Json(new { customer = Customer });
                case "GET /prefix/customers/42/subscriptions.json":
                    return Json(SubscriptionWrites == 0 ? Array.Empty<object>() : new[] { Subscription });
                case "POST /prefix/subscriptions.json":
                    var sub = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("subscription");
                    Assert.AreEqual(42, sub.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("annual", sub.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", sub.GetProperty("payment_collection_method").GetString());
                    Assert.IsFalse(string.IsNullOrWhiteSpace(sub.GetProperty("reference").GetString()));
                    if (RejectSubscription) return Json(new { errors = new[] { Key } }, HttpStatusCode.UnprocessableEntity);
                    Interlocked.Increment(ref SubscriptionWrites);
                    if (LoseResponses) throw new HttpRequestException("Connection lost");
                    return Json(Subscription, HttpStatusCode.Created);
                default: throw new InvalidOperationException("Unexpected Maxio operation");
            }
        }

        private static HttpResponseMessage Json(object body, HttpStatusCode code = HttpStatusCode.OK) =>
            new(code) { Content = JsonContent.Create(body) };
    }
}
