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
    private const string Shopper = "demouser@microsoft.com";
    private readonly BillingHandler _maxio = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Start()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<MaxioOptions>(options =>
                {
                    options.ApiKey = "fixture";
                    options.Subdomain = "unused";
                    options.ProductFamilyHandle = "membership";
                    options.BaseUrl = "https://billing.invalid/prefix";
                });
                services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => _maxio);
            }));
        _client = _app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
    }

    [TestCleanup]
    public void Stop()
    {
        _client.Dispose();
        _app.Dispose();
    }

    private async Task LoginAsync(string username = Shopper)
    {
        var login = await _client.PostAsJsonAsync("/api/authenticate", new
        {
            username, password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        Assert.IsFalse(string.IsNullOrWhiteSpace(token));
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    [TestMethod]
    public async Task RequiresBearerEvenWithAnIdentityCookie()
    {
        await LoginAsync();
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await EnrollAsync()).StatusCode);
        Assert.AreEqual(0, _maxio.Calls);
    }

    [TestMethod]
    public async Task ListsOnlyAvailableFamilyProductsAndValidatesBeforeCreatingCustomers()
    {
        await LoginAsync();
        var plans = (await _client.GetFromJsonAsync<JsonElement>(Plans)).GetProperty("plans");
        Assert.AreEqual(1, plans.GetArrayLength());
        Assert.AreEqual("monthly", plans[0].GetProperty("handle").GetString());
        Assert.AreEqual(1200, plans[0].GetProperty("priceInCents").GetInt32());
        Assert.AreEqual("EUR", plans[0].GetProperty("currency").GetString());

        foreach (var handle in new[] { "archived", "card", "foreign", "unknown" })
        {
            var response = await _client.PostAsJsonAsync(Subscribe, new { productHandle = handle });
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        }
        foreach (var json in new[] { "{}", "{", "", """{"productHandle":" "}""" })
        {
            var response = await _client.PostAsync(Subscribe, new StringContent(json, Encoding.UTF8, "application/json"));
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        }
        Assert.AreEqual(0, _maxio.CustomerWrites);
    }

    private Task<HttpResponseMessage> EnrollAsync() => _client.PostAsJsonAsync(Subscribe, new
    {
        productHandle = "monthly", customerId = 999, email = "ignored@example.org", userId = "ignored"
    });

    [TestMethod]
    public async Task DoubleClickCreatesOnceAndAccountReadsLiveDataForTokenOwnerOnly()
    {
        await LoginAsync();
        Assert.AreEqual(0, (await ReadMineAsync()).GetArrayLength());
        var responses = await Task.WhenAll(EnrollAsync(), EnrollAsync());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK },
            responses.Select(r => r.StatusCode).ToArray());
        foreach (var response in responses)
        {
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            var subscription = json.GetProperty("subscription");
            Assert.AreEqual(75, subscription.GetProperty("id").GetInt32());
            Assert.AreEqual(900, subscription.GetProperty("plan").GetProperty("priceInCents").GetInt32());
            Assert.AreEqual("active", subscription.GetProperty("state").GetString());
            Assert.AreEqual(DateTimeOffset.Parse("2030-08-01T00:00:00Z"), subscription.GetProperty("nextBillingAt").GetDateTimeOffset());
        }
        Assert.AreEqual(1, _maxio.CustomerWrites);
        Assert.AreEqual(1, _maxio.SubscriptionWrites);

        _maxio.State = "past_due";
        var account = await ReadMineAsync();
        Assert.AreEqual(1, account.GetArrayLength());
        Assert.AreEqual("past_due", account[0].GetProperty("state").GetString());
        await LoginAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await ReadMineAsync()).GetArrayLength());
        Assert.AreEqual(1, _maxio.CustomerWrites);
    }

    private async Task<JsonElement> ReadMineAsync() =>
        (await _client.GetFromJsonAsync<JsonElement>(Mine)).GetProperty("subscriptions");

    [TestMethod]
    public async Task ReconcilesConcurrentCustomerAndSubscriptionWritesFromAnotherInstance()
    {
        await LoginAsync();
        _maxio.CompetingWrite = true;
        var response = await EnrollAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(1, (await ReadMineAsync()).GetArrayLength());
        Assert.AreEqual(1, _maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task TimeoutAfterCreateDoesNotRepeatWriteOnRetry()
    {
        await LoginAsync();
        _maxio.LoseConfirmation = true;
        Assert.AreEqual(HttpStatusCode.GatewayTimeout, (await EnrollAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await EnrollAsync()).StatusCode);
        Assert.AreEqual(1, _maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task NeverForwardsProviderErrorsOrTreatsFailedLookupAsMissing()
    {
        await LoginAsync();
        _maxio.LookupFailure = true;
        var response = await EnrollAsync();
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private details"));
        Assert.AreEqual(0, _maxio.CustomerWrites);
    }

    [TestMethod]
    public async Task IncludesProductsBeyondTheFirstPage()
    {
        await LoginAsync();
        _maxio.FullFirstPage = true;
        var plans = (await _client.GetFromJsonAsync<JsonElement>(Plans)).GetProperty("plans");
        Assert.AreEqual(201, plans.GetArrayLength());
        Assert.AreEqual("monthly", plans[200].GetProperty("handle").GetString());
    }

    [TestMethod]
    public async Task RejectsMismatchedOwnerInMaxioResponse()
    {
        await LoginAsync();
        (await EnrollAsync()).EnsureSuccessStatusCode();
        _maxio.WrongOwner = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadGateway, (await EnrollAsync()).StatusCode);
        Assert.AreEqual(1, _maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task DuplicateTokenWithoutAnEnrollmentDoesNotReportSuccess()
    {
        await LoginAsync();
        _maxio.Unconfirmed = true;
        Assert.AreEqual(HttpStatusCode.Conflict, (await EnrollAsync()).StatusCode);
        Assert.AreEqual(0, (await ReadMineAsync()).GetArrayLength());
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public int Calls, CustomerWrites, SubscriptionWrites;
        public bool CompetingWrite, LoseConfirmation, LookupFailure, FullFirstPage, WrongOwner, Unconfirmed;
        public string State = "active";
        private string? _reference;
        private object Customer => new { id = 42, reference = _reference };
        private static object Product(string handle = "monthly", bool card = false, string family = "membership",
            string? archived = null) => new
        {
            name = "Monthly membership", handle, price_in_cents = 1200, interval = 1, interval_unit = "month",
            require_credit_card = card, archived_at = archived, product_family = new { handle = family }
        };

        private object Enrollment => new
        {
            subscription = new
            {
                id = 75, state = State, customer = WrongOwner ? new { id = 99 } : Customer,
                product = Product(), product_price_in_cents = 900,
                currency = "EUR", next_assessment_at = "2030-08-01T00:00:00Z"
            }
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.AreEqual("billing.invalid", request.RequestUri!.Host);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("fixture:x")),
                request.Headers.Authorization?.ToString());
            var url = request.RequestUri;
            if (request.Method == HttpMethod.Get)
            {
                switch (url.AbsolutePath)
                {
                    case "/prefix/site.json":
                        return Json(new { site = new { currency = "EUR" } });
                    case "/prefix/product_families/handle:membership/products.json":
                        if (FullFirstPage && url.Query.StartsWith("?page=1&per_page=200&", StringComparison.Ordinal))
                            return Json(Enumerable.Range(0, 200).Select(i => new { product = Product($"plan-{i}") }));
                        return Json(new[] { Product(), Product("archived", archived: "2021-01-01T00:00:00Z"),
                            Product("card", card: true), Product("foreign", family: "other") }
                            .Select(product => new { product }));
                    case "/prefix/customers/lookup.json":
                        if (LookupFailure) return Json("private details", HttpStatusCode.TooManyRequests);
                        return _reference != null && url.Query == "?reference=" + _reference
                            ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                    case "/prefix/customers/42/subscriptions.json":
                        return Json(SubscriptionWrites == 0 ? Array.Empty<object>() : new[] { Enrollment });
                }
            }

            Assert.AreEqual(HttpMethod.Post, request.Method);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            Assert.IsFalse(string.IsNullOrWhiteSpace(body.GetProperty("uniqueness_token").GetString()));
            if (url.AbsolutePath == "/prefix/customers.json")
            {
                CustomerWrites++;
                var customer = body.GetProperty("customer");
                Assert.AreEqual(Shopper, customer.GetProperty("email").GetString());
                _reference = customer.GetProperty("reference").GetString();
                Assert.IsTrue(Guid.TryParse(_reference!.Replace("eshop-", ""), out _));
                return CompetingWrite ? Json("duplicate", HttpStatusCode.UnprocessableEntity)
                    : Json(new { customer = Customer }, HttpStatusCode.Created);
            }

            Assert.AreEqual("/prefix/subscriptions.json", url.AbsolutePath);
            var subscription = body.GetProperty("subscription");
            Assert.AreEqual(42, subscription.GetProperty("customer_id").GetInt32());
            Assert.AreEqual("monthly", subscription.GetProperty("product_handle").GetString());
            Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
            if (Unconfirmed) return Json("duplicate", HttpStatusCode.Conflict);
            SubscriptionWrites++;
            await Task.Delay(30, ct);
            if (LoseConfirmation) throw new TaskCanceledException();
            return CompetingWrite ? Json("duplicate", HttpStatusCode.Conflict) : Json(Enrollment, HttpStatusCode.Created);
        }

        private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(body) };
    }
}
