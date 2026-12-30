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
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private readonly BillingHandler _billing = new();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void SetUp()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.PostConfigure<MaxioOptions>(options =>
                {
                    options.BaseUrl = "https://billing.example.org/prefix";
                    options.Subdomain = "ignored";
                    options.ApiKey = "test-key";
                    options.ProductFamilyHandle = "books";
                });
                services.AddHttpClient(nameof(MaxioClient)).ConfigurePrimaryHttpMessageHandler(() => _billing);
            }));
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
    }

    [TestCleanup]
    public void TearDown()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private async Task SignInAsync(string username = "demouser@microsoft.com")
    {
        var response = await _client.PostAsJsonAsync("/api/authenticate",
            new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var auth = await response.Content.ReadFromJsonAsync<JsonElement>();
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", auth.GetProperty("token").GetString());
    }

    private Task<HttpResponseMessage> SubscribeAsync(string planHandle = "reader") =>
        _client.PostAsJsonAsync("/api/subscriptions", new { planHandle });

    private async Task<JsonElement> MySubscriptionsAsync() =>
        (await _client.GetFromJsonAsync<JsonElement>("/api/my-subscriptions")).GetProperty("subscriptions");

    [TestMethod]
    public async Task AllRoutesRequireBearerAuthenticationEvenWithIdentityCookie()
    {
        await SignInAsync();
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(0, _billing.Requests);
    }

    [TestMethod]
    public async Task CatalogAndEnrollmentOnlyAllowAvailableFamilyPlans()
    {
        await SignInAsync();
        var result = await _client.GetFromJsonAsync<JsonElement>("/api/subscription-plans");
        var plan = result.GetProperty("plans").EnumerateArray().Single();
        Assert.AreEqual("reader", plan.GetProperty("handle").GetString());
        Assert.AreEqual(1350, plan.GetProperty("priceInCents").GetInt32());
        Assert.AreEqual("EUR", plan.GetProperty("currency").GetString());
        foreach (var handle in new[] { "", " ", "retired", "card", "foreign", "unknown" })
        {
            Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(handle)).StatusCode);
        }

        var spoof = await _client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "reader", customerId = 8 });
        Assert.AreEqual(HttpStatusCode.BadRequest, spoof.StatusCode);
        Assert.AreEqual(0, _billing.CustomerPosts);
        Assert.AreEqual(0, _billing.SubscriptionPosts);
    }

    [TestMethod]
    public async Task DoubleClickCreatesOneSubscriptionAndReadsLiveAccountDataOnlyForOwner()
    {
        await SignInAsync();
        Assert.AreEqual(0, (await MySubscriptionsAsync()).GetArrayLength());
        Assert.AreEqual(0, _billing.CustomerPosts);

        var responses = await Task.WhenAll(SubscribeAsync(), SubscribeAsync());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK },
            responses.Select(r => r.StatusCode).ToArray());
        foreach (var response in responses)
        {
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            var subscription = result.GetProperty("subscription");
            Assert.AreEqual(23, subscription.GetProperty("id").GetInt32());
            Assert.AreEqual("active", subscription.GetProperty("state").GetString());
            Assert.AreEqual(1250, subscription.GetProperty("plan").GetProperty("priceInCents").GetInt32());
            Assert.AreEqual(DateTimeOffset.Parse("2030-03-01T12:00:00Z"),
                subscription.GetProperty("nextBillingDate").GetDateTimeOffset());
        }

        _billing.State = "past_due";
        var mine = (await MySubscriptionsAsync()).EnumerateArray().Single();
        Assert.AreEqual("past_due", mine.GetProperty("state").GetString());
        await SignInAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await MySubscriptionsAsync()).GetArrayLength());
        Assert.AreEqual(1, _billing.CustomerPosts);
        Assert.AreEqual(1, _billing.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ReconcilesCompetingCreatesOnValidationErrors()
    {
        await SignInAsync();
        _billing.CompetingWriter = true;
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, (await MySubscriptionsAsync()).GetArrayLength());
        Assert.AreEqual(1, _billing.CustomerPosts);
        Assert.AreEqual(1, _billing.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ClosedSubscriptionIsVisibleAndDoesNotTriggerAnotherCharge()
    {
        await SignInAsync();
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync()).StatusCode);
        _billing.State = "canceled";
        Assert.AreEqual(HttpStatusCode.Conflict, (await SubscribeAsync()).StatusCode);
        var mine = (await MySubscriptionsAsync()).EnumerateArray().Single();
        Assert.AreEqual("canceled", mine.GetProperty("state").GetString());
        Assert.AreEqual(1, _billing.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ValidationFailureKeepsCustomerForRetryAndHidesProviderDetails()
    {
        await SignInAsync();
        _billing.RejectSubscription = true;
        var failed = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, failed.StatusCode);
        Assert.IsFalse((await failed.Content.ReadAsStringAsync()).Contains("private provider detail"));
        Assert.AreEqual(0, (await MySubscriptionsAsync()).GetArrayLength());
        _billing.RejectSubscription = false;
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.CustomerPosts);
        Assert.AreEqual(2, _billing.SubscriptionPosts);
    }

    [TestMethod]
    public async Task LostResponseDoesNotReplayWriteAndRetryFindsExistingEnrollment()
    {
        await SignInAsync();
        _billing.LoseResponse = true;
        var failed = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.IsFalse((await failed.Content.ReadAsStringAsync()).Contains("internal detail"));
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.SubscriptionPosts);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public int Requests;
        public int CustomerPosts;
        public int SubscriptionPosts;
        public bool CompetingWriter;
        public bool RejectSubscription;
        public bool LoseResponse;
        public string State = "active";
        private string? _customerReference;
        private string? _subscriptionReference;

        private static object Product(string handle, string family = "books", bool card = false) => new
        {
            handle, name = "Reader", price_in_cents = 1350, interval = 1, interval_unit = "month",
            product_family = new { handle = family }, require_credit_card = card,
            archived_at = handle == "retired" ? "2024-01-01T00:00:00Z" : null
        };

        private object Customer => new { id = 7, reference = _customerReference };
        private object Enrollment => new
        {
            subscription = new
            {
                id = 23, reference = _subscriptionReference, state = State, customer = Customer,
                product = Product("reader"), product_price_in_cents = 1250, currency = "EUR",
                next_assessment_at = "2030-03-01T12:00:00Z"
            }
        };

        private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(body) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Requests);
            var uri = request.RequestUri!;
            Assert.AreEqual("https://billing.example.org", uri.GetLeftPart(UriPartial.Authority));
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:x")),
                request.Headers.Authorization?.ToString());
            Assert.AreEqual("application/json", request.Headers.Accept.Single().MediaType);
            switch (request.Method.Method, uri.AbsolutePath)
            {
                case ("GET", "/prefix/site.json"):
                    return Json(new { site = new { currency = "EUR", relationship_invoicing_enabled = true } });
                case ("GET", "/prefix/product_families/handle:books/products.json"):
                    Assert.AreEqual("?page=1&per_page=200", uri.Query);
                    return Json(new[] { Product("reader"), Product("foreign", "other"), Product("retired"),
                        Product("card", card: true) }.Select(product => new { product }));
                case ("GET", "/prefix/customers/lookup.json"):
                    return _customerReference != null && uri.Query == "?reference=" + _customerReference
                        ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                case ("POST", "/prefix/customers.json"):
                    Interlocked.Increment(ref CustomerPosts);
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(token)).GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    Assert.IsFalse(string.IsNullOrWhiteSpace(customer.GetProperty("first_name").GetString()));
                    Assert.IsFalse(string.IsNullOrWhiteSpace(customer.GetProperty("last_name").GetString()));
                    _customerReference = customer.GetProperty("reference").GetString();
                    return CompetingWriter
                        ? Json(new { errors = new { customer = "reference taken" } }, HttpStatusCode.UnprocessableEntity)
                        : Json(new { customer = Customer });
                case ("GET", "/prefix/customers/7/subscriptions.json"):
                    return Json(_subscriptionReference == null ? Array.Empty<object>() : new[] { Enrollment });
                case ("POST", "/prefix/subscriptions.json"):
                    Interlocked.Increment(ref SubscriptionPosts);
                    await Task.Delay(30, token);
                    var sub = (await request.Content!.ReadFromJsonAsync<JsonElement>(token)).GetProperty("subscription");
                    Assert.AreEqual(7, sub.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("reader", sub.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", sub.GetProperty("payment_collection_method").GetString());
                    if (RejectSubscription)
                    {
                        return Json(new { errors = new[] { "private provider detail" } }, HttpStatusCode.UnprocessableEntity);
                    }

                    _subscriptionReference = sub.GetProperty("reference").GetString();
                    if (LoseResponse)
                    {
                        throw new HttpRequestException("internal detail");
                    }

                    return CompetingWriter
                        ? Json(new { errors = new[] { "reference taken" } }, HttpStatusCode.UnprocessableEntity)
                        : Json(Enrollment, HttpStatusCode.Created);
                default:
                    throw new InvalidOperationException("Unexpected billing request");
            }
        }
    }
}
