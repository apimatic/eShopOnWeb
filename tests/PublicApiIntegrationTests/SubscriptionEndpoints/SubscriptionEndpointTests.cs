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
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    private readonly BillingHandler _maxio = new();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void SetUp()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<MaxioOptions>(options =>
                {
                    options.BaseUrl = "https://billing.invalid/prefix";
                    options.Subdomain = null;
                    options.ProductFamilyHandle = "courses";
                    options.ApiKey = "test-only";
                });
                services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => _maxio);
            }));
        _client = ProgramTest.CreateHttpsClient(_factory);
        _client.DefaultRequestHeaders.Authorization = new("Bearer", ApiTokenHelper.GetNormalUserToken());
    }

    [TestCleanup]
    public void CleanUp()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    [TestMethod]
    public async Task RequiresBearerForAllRoutes()
    {
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, _maxio.Calls);
    }

    [TestMethod]
    public async Task ListsOnlyEligibleProductsAndValidatesBeforeWriting()
    {
        var result = await _client.GetFromJsonAsync<JsonElement>("/api/subscription-plans");
        var plan = result.GetProperty("plans").EnumerateArray().Single();
        Assert.AreEqual("monthly", plan.GetProperty("productHandle").GetString());
        Assert.AreEqual("CAD", plan.GetProperty("currency").GetString());
        Assert.AreEqual(1234, plan.GetProperty("priceInCents").GetInt32());

        foreach (var handle in new[] { "", "other", "old", "card", "unknown" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(handle)).StatusCode);

        Assert.AreEqual(0, (await MineAsync()).GetArrayLength());
        Assert.AreEqual(0, _maxio.CustomerWrites);
        Assert.AreEqual(0, _maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConcurrentAndRepeatedSignupUsesOneCustomerAndOneSubscription()
    {
        var results = await Task.WhenAll(SubscribeAsync(), SubscribeAsync());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK },
            results.Select(r => r.StatusCode).ToArray());
        foreach (var response in results)
        {
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            var subscription = json.GetProperty("subscription");
            Assert.AreEqual(27, subscription.GetProperty("id").GetInt32());
            Assert.AreEqual("active", subscription.GetProperty("state").GetString());
            Assert.AreEqual("monthly", subscription.GetProperty("plan").GetProperty("productHandle").GetString());
            Assert.AreEqual(DateTimeOffset.Parse("2030-04-01T08:00:00Z"),
                subscription.GetProperty("nextBillingAt").GetDateTimeOffset());
        }

        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _maxio.CustomerWrites);
        Assert.AreEqual(1, _maxio.SubscriptionWrites);
        _maxio.State = "past_due";
        var mine = await MineAsync();
        Assert.AreEqual("past_due", mine.EnumerateArray().Single().GetProperty("state").GetString());

        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(0, (await MineAsync()).GetArrayLength());
    }

    [TestMethod]
    public async Task ReconcilesCustomerConflictAndLostSubscriptionResponseWithoutReposting()
    {
        _maxio.LoseResponses = true;
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, (await MineAsync()).GetArrayLength());
        Assert.AreEqual(1, _maxio.CustomerWrites);
        Assert.AreEqual(1, _maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ThrottlingBacksOffAndDoesNotExposeProviderResponse()
    {
        _maxio.Throttle = true;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private details"));
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _maxio.Calls);
    }

    private Task<HttpResponseMessage> SubscribeAsync(string handle = "monthly") =>
        _client.PostAsJsonAsync("/api/subscriptions", new { productHandle = handle, userId = "spoofed", email = "spoofed" });

    private async Task<JsonElement> MineAsync() =>
        (await _client.GetFromJsonAsync<JsonElement>("/api/my-subscriptions")).GetProperty("subscriptions");

    private sealed class BillingHandler : HttpMessageHandler
    {
        public int Calls, CustomerWrites, SubscriptionWrites;
        public bool LoseResponses, Throttle;
        public string State = "active";
        private string? _reference;
        private Guid _customerToken;
        private bool _subscribed;

        private static object Product(string handle, string family = "courses", string? archived = null, bool card = false) =>
            new
            {
                handle, name = "Monthly", price_in_cents = 1234, interval = 1, interval_unit = "month",
                product_family = new { handle = family }, archived_at = archived, require_credit_card = card
            };

        private object Customer => new { id = 17, reference = _reference };
        private object Subscription => new
        {
            subscription = new
            {
                id = 27, customer = Customer, product = Product("monthly"), state = State, currency = "CAD",
                next_assessment_at = "2030-04-01T08:00:00Z", current_period_ends_at = "2030-04-15T08:00:00Z"
            }
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            Assert.AreEqual("test-only:X", Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)));
            if (Throttle)
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("private details") };

            switch (request.Method.Method + " " + uri.AbsolutePath)
            {
                case "GET /prefix/site.json":
                    return Json(new { site = new { currency = "CAD" } });
                case "GET /prefix/product_families/handle:courses/products.json":
                    return Json(new[]
                    {
                        new { product = Product("monthly") }, new { product = Product("other", "unrelated") },
                        new { product = Product("old", archived: "2024-01-01T00:00:00Z") },
                        new { product = Product("card", card: true) }
                    });
                case "GET /prefix/customers/lookup.json":
                    return _reference != null && uri.Query == $"?reference={_reference}"
                        ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                case "POST /prefix/customers.json":
                    Interlocked.Increment(ref CustomerWrites);
                    var create = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                    _customerToken = create.GetProperty("uniqueness_token").GetGuid();
                    var customer = create.GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    await Task.Delay(30, ct);
                    _reference = customer.GetProperty("reference").GetString();
                    Assert.IsFalse(string.IsNullOrWhiteSpace(_reference) || _reference.Contains("spoofed"));
                    return LoseResponses ? new HttpResponseMessage(HttpStatusCode.Conflict) : Json(new { customer = Customer });
                case "GET /prefix/customers/17/subscriptions.json":
                    return Json(_subscribed ? new[] { Subscription } : Array.Empty<object>());
                case "POST /prefix/subscriptions.json":
                    Interlocked.Increment(ref SubscriptionWrites);
                    var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                    Assert.AreNotEqual(_customerToken, body.GetProperty("uniqueness_token").GetGuid());
                    var enrollment = body.GetProperty("subscription");
                    Assert.AreEqual("monthly", enrollment.GetProperty("product_handle").GetString());
                    Assert.AreEqual(17, enrollment.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("remittance", enrollment.GetProperty("payment_collection_method").GetString());
                    _subscribed = true;
                    if (LoseResponses) throw new TaskCanceledException();
                    return Json(Subscription, HttpStatusCode.Created);
                default:
                    throw new AssertFailedException($"Unexpected billing request: {uri.AbsolutePath}");
            }
        }

        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(value) };
    }
}
