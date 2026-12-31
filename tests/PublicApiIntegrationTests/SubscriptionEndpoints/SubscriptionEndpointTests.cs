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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    private readonly BillingHandler _billing = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void SetUp()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<MaxioOptions>(options =>
                {
                    options.BaseUrl = "https://billing.invalid/prefix";
                    options.Subdomain = null;
                    options.ApiKey = "test-credential";
                    options.ProductFamilyHandle = "test-family";
                });
                services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => _billing);
            }));
        _client = ProgramTest.CreateHttpsClient(_app);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
    }

    [TestCleanup]
    public void CleanUp()
    {
        _client.Dispose();
        _app.Dispose();
    }

    private Task<HttpResponseMessage> SubscribeAsync(string handle = "yearbook") =>
        _client.PostAsJsonAsync("/api/subscriptions", new { productHandle = handle });

    [TestMethod]
    public async Task AllRoutesRequireBearerToken()
    {
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(0, _billing.Requests);
    }

    [TestMethod]
    public async Task ListsOnlyAvailableFamilyPlansAndRejectsInvalidInputBeforeWriting()
    {
        var plans = (await _client.GetFromJsonAsync<JsonElement>("/api/subscription-plans")).GetProperty("plans");
        Assert.AreEqual(1, plans.GetArrayLength());
        Assert.AreEqual("yearbook", plans[0].GetProperty("handle").GetString());
        Assert.AreEqual(2400, plans[0].GetProperty("priceInCents").GetInt32());
        Assert.AreEqual("CAD", plans[0].GetProperty("currency").GetString());
        foreach (var handle in new[] { "", "unknown", "archived", "card", "other-family" })
        {
            Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(handle)).StatusCode);
        }
        var spoof = await _client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "yearbook", customerId = 999 });
        Assert.AreEqual(HttpStatusCode.BadRequest, spoof.StatusCode);
        Assert.AreEqual(0, _billing.CustomerWrites);
        Assert.AreEqual(0, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task DoubleClickCreatesOnceAndAccountShowsCurrentBillingDataForOnlyThatShopper()
    {
        var login = await _client.PostAsJsonAsync("/api/authenticate",
            new { username = "DemoUser@microsoft.com", password = AuthorizationConstants.DEFAULT_PASSWORD });
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var results = await Task.WhenAll(SubscribeAsync(), SubscribeAsync());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK },
            results.Select(r => r.StatusCode).ToArray());
        foreach (var response in results)
        {
            var sub = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
            Assert.AreEqual(71, sub.GetProperty("id").GetInt32());
            Assert.AreEqual("active", sub.GetProperty("state").GetString());
            Assert.AreEqual(1800, sub.GetProperty("plan").GetProperty("priceInCents").GetInt32());
            Assert.AreEqual(15, sub.GetProperty("nextBillingDate").GetDateTimeOffset().Day);
        }
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
        _billing.State = "past_due";
        var account = await _client.GetFromJsonAsync<JsonElement>("/api/my-subscriptions");
        Assert.AreEqual("past_due", account.GetProperty("subscriptions")[0].GetProperty("state").GetString());

        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        var other = await _client.GetFromJsonAsync<JsonElement>("/api/my-subscriptions");
        Assert.AreEqual(0, other.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(1, _billing.CustomerWrites);
    }

    [TestMethod]
    public async Task RejectsSubscriptionWithoutExposingMaxioErrorOrRetryingWrite()
    {
        _billing.RejectSubscription = true;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private detail"));
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ReconcilesCustomerRaceAndLostSubscriptionResponse()
    {
        _billing.CustomerRace = true;
        _billing.LoseResponse = true;
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    [TestMethod]
    [DataRow(401, 502)]
    [DataRow(429, 503)]
    [DataRow(500, 502)]
    [DataRow(504, 504)]
    public async Task LookupFailureDoesNotCreateCustomerOrLeakResponse(int upstream, int expected)
    {
        _billing.LookupError = (HttpStatusCode)upstream;
        var response = await SubscribeAsync();
        Assert.AreEqual(expected, (int)response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private detail"));
        Assert.AreEqual(0, _billing.CustomerWrites);
        Assert.AreEqual(0, _billing.SubscriptionWrites);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        private string? _reference;
        public int Requests;
        public int CustomerWrites;
        public int SubscriptionWrites;
        public bool CustomerRace;
        public bool LoseResponse;
        public bool RejectSubscription;
        public HttpStatusCode? LookupError;
        public string State = "active";

        private object Customer => new { id = 35, reference = _reference };
        private static object Product => new
        {
            name = "Yearbook", handle = "yearbook", price_in_cents = 2400, interval = 12, interval_unit = "month",
            product_family = new { handle = "test-family" }, require_credit_card = false
        };
        private object Subscription => new
        {
            subscription = new
            {
                id = 71, customer = Customer, product = Product, state = State, currency = "CAD",
                product_price_in_cents = 1800, next_assessment_at = "2030-02-15T00:00:00Z",
                current_period_ends_at = "2030-02-20T00:00:00Z"
            }
        };

        private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(body) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-credential:x")),
                request.Headers.Authorization?.ToString());
            switch ($"{request.Method} {uri.AbsolutePath}")
            {
                case "GET /prefix/site.json":
                    return Json(new { site = new { currency = "CAD", relationship_invoicing_enabled = true } });
                case "GET /prefix/product_families/handle:test-family/products.json":
                    Assert.IsTrue(uri.Query.Contains("include_archived=false"));
                    var family = new { handle = "test-family" };
                    return Json(new object[]
                    {
                        new { product = Product },
                        new { product = new { handle = "archived", product_family = family, archived_at = "2020-01-01T00:00:00Z" } },
                        new { product = new { handle = "card", product_family = family, require_credit_card = true } },
                        new { product = new { handle = "other-family", product_family = new { handle = "other" } } }
                    });
                case "GET /prefix/customers/lookup.json":
                    if (LookupError.HasValue) return Json(new { errors = new[] { "private detail" } }, LookupError.Value);
                    return _reference != null && uri.Query == $"?reference={_reference}"
                        ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                case "POST /prefix/customers.json":
                    Interlocked.Increment(ref CustomerWrites);
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    _reference = customer.GetProperty("reference").GetString();
                    Assert.IsFalse(string.IsNullOrWhiteSpace(_reference));
                    return CustomerRace
                        ? Json(new { errors = new { customer = "Reference already used" } }, HttpStatusCode.UnprocessableEntity)
                        : Json(new { customer = Customer });
                case "GET /prefix/customers/35/subscriptions.json":
                    return Json(SubscriptionWrites == 0 || RejectSubscription ? Array.Empty<object>() : new[] { Subscription });
                case "POST /prefix/subscriptions.json":
                    var signup = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("subscription");
                    Assert.AreEqual(35, signup.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("yearbook", signup.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", signup.GetProperty("payment_collection_method").GetString());
                    Assert.IsFalse(string.IsNullOrWhiteSpace(signup.GetProperty("reference").GetString()));
                    await Task.Delay(30, ct);
                    Interlocked.Increment(ref SubscriptionWrites);
                    if (RejectSubscription)
                    {
                        return Json(new { errors = new[] { "private detail" } }, HttpStatusCode.UnprocessableEntity);
                    }
                    if (LoseResponse) throw new HttpRequestException();
                    return Json(Subscription, HttpStatusCode.Created);
                default:
                    throw new InvalidOperationException("Unexpected billing request");
            }
        }
    }
}
