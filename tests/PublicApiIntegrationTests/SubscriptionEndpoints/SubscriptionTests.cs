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
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private readonly BillingHandler _billing = new();
    private WebApplicationFactory<Program> _application = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<MaxioOptions>(options =>
                {
                    options.ApiKey = "stub";
                    options.Subdomain = "";
                    options.BaseUrl = "https://billing.invalid/prefix";
                    options.ProductFamilyHandle = "winter";
                });
                services.AddHttpClient(nameof(MaxioClient)).ConfigurePrimaryHttpMessageHandler(() => _billing);
            }));
        _client = _application.CreateClient(ProgramTest.ClientOptions);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client.Dispose();
        _application.Dispose();
    }

    [TestMethod]
    public async Task AllRoutesRequireBearerEvenWithLoginCookie()
    {
        _client.DefaultRequestHeaders.Authorization = null;
        await LoginAsync();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, _billing.Calls);
    }

    [TestMethod]
    public async Task OnlyEligiblePlansCanBeSelectedAndBodyCannotSetIdentity()
    {
        var result = await _client.GetFromJsonAsync<PlansResponse>("/api/subscription-plans");
        var plan = result!.Plans.Single();
        Assert.AreEqual("snow", plan.ProductHandle);
        Assert.AreEqual(1250L, plan.PriceInCents);
        foreach (var handle in new[] { "archived", "needs-card", "outside", "unknown" })
        {
            var response = await _client.PostAsJsonAsync("/api/subscriptions", new { productHandle = handle });
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        }
        var spoofed = await _client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "snow", customerId = 7 });
        Assert.AreEqual(HttpStatusCode.BadRequest, spoofed.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync("/api/subscriptions", new { })).StatusCode);
        Assert.AreEqual(0, _billing.CustomerPosts);
    }

    [TestMethod]
    public async Task ConcurrentSubmitsAndSubsequentReadsUseOneCustomerAndOneSubscription()
    {
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync());
        Assert.AreEqual(0, (await MineAsync()).Subscriptions.Count);
        Assert.AreEqual(0, _billing.CustomerPosts);

        var responses = await Task.WhenAll(SubscribeAsync(), SubscribeAsync(), SubscribeAsync());
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(2, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, _billing.CustomerPosts);
        Assert.AreEqual(1, _billing.SubscriptionPosts);
        var subscription = (await MineAsync()).Subscriptions.Single();
        Assert.AreEqual("snow", subscription.Plan.ProductHandle);
        Assert.AreEqual(950L, subscription.Plan.PriceInCents);
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual("CAD", subscription.Currency);
        Assert.AreEqual(DateTimeOffset.Parse("2030-03-01T00:00:00Z"), subscription.NextBillingAt);
        foreach (var response in responses)
            Assert.AreEqual(subscription, await response.Content.ReadFromJsonAsync<ShopperSubscription>());

        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(0, (await MineAsync()).Subscriptions.Count);
    }

    [TestMethod]
    public async Task RaceAndLostResponseAreReconciledWithoutRepeatingWrites()
    {
        _billing.CustomerRace = true;
        _billing.LoseSubscriptionResponse = true;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(1, _billing.CustomerPosts);
        Assert.AreEqual(1, _billing.SubscriptionPosts);
        Assert.AreEqual(1, (await MineAsync()).Subscriptions.Count);
    }

    [TestMethod]
    public async Task RejectsUnexpectedOwnerEvenWhenReturnedByCustomerEndpoint()
    {
        (await SubscribeAsync()).EnsureSuccessStatusCode();
        _billing.WrongOwner = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadGateway, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ProviderValidationDetailsArePrivate()
    {
        _billing.RejectSubscription = true;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private"));
        Assert.AreEqual(0, (await MineAsync()).Subscriptions.Count);
    }

    [DataTestMethod]
    [DataRow(401, 502)]
    [DataRow(429, 503)]
    [DataRow(504, 504)]
    public async Task FailedCustomerLookupNeverCreatesACustomer(int upstream, int expected)
    {
        _billing.LookupFailure = (HttpStatusCode)upstream;
        var response = await SubscribeAsync();
        Assert.AreEqual(expected, (int)response.StatusCode);
        Assert.AreEqual(0, _billing.CustomerPosts);
        Assert.AreEqual(0, _billing.SubscriptionPosts);
    }

    private async Task<string> LoginAsync()
    {
        var response = await _client.PostAsJsonAsync("/api/authenticate", new
        {
            username = "demouser@microsoft.com",
            password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        return (await response.Content.ReadFromJsonAsync<AuthenticateResponse>())!.Token;
    }

    private Task<HttpResponseMessage> SubscribeAsync() =>
        _client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "snow" });

    private async Task<SubscriptionsResponse> MineAsync() =>
        (await _client.GetFromJsonAsync<SubscriptionsResponse>("/api/my-subscriptions"))!;

    private sealed class BillingHandler : HttpMessageHandler
    {
        public int Calls, CustomerPosts, SubscriptionPosts;
        public HttpStatusCode? LookupFailure;
        public bool CustomerRace, LoseSubscriptionResponse, WrongOwner, RejectSubscription;
        private string? _customerReference;
        private string? _subscriptionReference;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("stub:x")), request.Headers.Authorization!.ToString());
            Assert.AreEqual("application/json", request.Headers.Accept.Single().MediaType);
            switch (request.Method.Method, uri.AbsolutePath)
            {
                case ("GET", "/prefix/product_families/handle:winter/products.json"):
                    Assert.AreEqual("?page=1&per_page=200", uri.Query);
                    return Json(new[] { Product("snow"), Product("archived"), Product("needs-card"), Product("outside") });
                case ("GET", "/prefix/customers/lookup.json"):
                    if (LookupFailure.HasValue)
                        return new HttpResponseMessage(LookupFailure.Value);

                    return _customerReference != null && uri.Query == "?reference=" + _customerReference
                        ? Json(Customer()) : new HttpResponseMessage(HttpStatusCode.NotFound);
                case ("POST", "/prefix/customers.json"):
                    Interlocked.Increment(ref CustomerPosts);
                    await Task.Delay(30, ct);
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    _customerReference = customer.GetProperty("reference").GetString();
                    Assert.IsFalse(string.IsNullOrWhiteSpace(_customerReference));
                    return CustomerRace
                        ? Json(new { errors = new { customer = "duplicate" } }, HttpStatusCode.UnprocessableEntity)
                        : Json(Customer());
                case ("GET", "/prefix/customers/42/subscriptions.json"):
                    return Json(_subscriptionReference == null ? Array.Empty<object>() : new[] { Subscription() });
                case ("POST", "/prefix/subscriptions.json"):
                    Interlocked.Increment(ref SubscriptionPosts);
                    var subscription = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("subscription");
                    Assert.AreEqual(42, subscription.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("snow", subscription.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                    if (RejectSubscription)
                        return Json(new { errors = new[] { "private billing details" } }, HttpStatusCode.UnprocessableEntity);

                    _subscriptionReference = subscription.GetProperty("reference").GetString();
                    if (LoseSubscriptionResponse)
                        throw new HttpRequestException("Response lost");

                    return Json(Subscription(), HttpStatusCode.Created);
                default:
                    throw new AssertFailedException($"Unexpected {request.Method} request to {uri.AbsolutePath}");
            }
        }

        private object Subscription() => new
        {
            subscription = new
            {
                id = 90, reference = _subscriptionReference, state = "active", currency = "CAD",
                customer = new { id = WrongOwner ? 43 : 42, reference = _customerReference },
                product = ProductData("snow"),
                product_price_in_cents = 950,
                current_period_ends_at = "2030-02-28T00:00:00Z", next_assessment_at = "2030-03-01T00:00:00Z"
            }
        };

        private object Customer() => new { customer = new { id = 42, reference = _customerReference } };

        private static object ProductData(string handle) => new
        {
            handle, name = "Snow", price_in_cents = 1250, interval = 1, interval_unit = "month",
            product_family = new { handle = handle == "outside" ? "other" : "winter" },
            archived_at = handle == "archived" ? "2021-01-01T12:00:00Z" : null,
            require_credit_card = handle == "needs-card"
        };

        private static object Product(string handle) => new { product = ProductData(handle) };

        private static HttpResponseMessage Json(object data, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(data) };
    }
}
