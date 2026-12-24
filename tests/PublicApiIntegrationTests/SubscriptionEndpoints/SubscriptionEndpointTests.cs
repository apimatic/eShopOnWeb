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
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    private const string Plans = "/api/subscription-plans";
    private const string Subscribe = "/api/subscriptions";
    private const string Mine = "/api/my-subscriptions";
    private static readonly object Request = new { planHandle = "monthly" };

    private readonly MaxioHandler _maxio = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Setup()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Maxio:ApiKey", "test-key");
            builder.UseSetting("Maxio:Subdomain", "unused");
            builder.UseSetting("Maxio:ProductFamilyHandle", "test-family");
            builder.UseSetting("Maxio:BaseUrl", "https://billing.invalid/prefix");
            builder.ConfigureTestServices(services => services.AddHttpClient(nameof(MaxioClient))
                .ConfigurePrimaryHttpMessageHandler(() => _maxio));
        });
        _client = _app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client.Dispose();
        _app.Dispose();
    }

    [TestMethod]
    public async Task RequiresBearerOnAllRoutesAndRejectsInvalidRequestsBeforeWriting()
    {
        Assert.AreEqual(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync(Subscribe, new { })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync(Subscribe,
            new { planHandle = "monthly", customerId = 42 })).StatusCode);
        foreach (var handle in new[] { "archived", "card", "other-family", "unknown" })
        {
            var response = await _client.PostAsJsonAsync(Subscribe, new { planHandle = handle });
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        }
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.PostAsJsonAsync(Subscribe, Request)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(0, _maxio.CustomerPosts);
        Assert.AreEqual(0, _maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task DoubleClickEnrollsOnceAndAccountReadsLiveStateForOnlyThisShopper()
    {
        var plans = (await _client.GetFromJsonAsync<JsonElement>(Plans)).GetProperty("plans");
        Assert.AreEqual(1, plans.GetArrayLength());
        Assert.AreEqual("monthly", plans[0].GetProperty("handle").GetString());
        Assert.AreEqual("CAD", plans[0].GetProperty("currency").GetString());
        Assert.AreEqual(0, (await AccountAsync()).GetArrayLength());
        Assert.AreEqual(0, _maxio.CustomerPosts);

        var results = await Task.WhenAll(_client.PostAsJsonAsync(Subscribe, Request), _client.PostAsJsonAsync(Subscribe, Request));
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, results.Select(r => r.StatusCode).ToArray());
        foreach (var response in results)
        {
            var item = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
            Assert.AreEqual(61, item.GetProperty("id").GetInt32());
            Assert.AreEqual(1234, item.GetProperty("plan").GetProperty("priceInCents").GetInt32());
            Assert.AreEqual("active", item.GetProperty("state").GetString());
            Assert.AreEqual(DateTimeOffset.Parse("2030-07-01T00:00:00Z"), item.GetProperty("nextBillingDate").GetDateTimeOffset());
        }
        Assert.AreEqual(1, _maxio.CustomerPosts);
        Assert.AreEqual(1, _maxio.SubscriptionPosts);
        _maxio.State = "past_due";
        Assert.AreEqual("past_due", (await AccountAsync())[0].GetProperty("state").GetString());
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(0, (await AccountAsync()).GetArrayLength());
    }

    [TestMethod]
    public async Task ReconcilesCustomerRaceAndLostSubscriptionResponseWithoutReposting()
    {
        _maxio.CustomerRace = true;
        _maxio.LoseSubscriptionResponse = true;
        var response = await _client.PostAsJsonAsync(Subscribe, Request);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(1, _maxio.CustomerPosts);
        Assert.AreEqual(1, _maxio.SubscriptionPosts);
        Assert.AreEqual(1, (await AccountAsync()).GetArrayLength());
    }

    [TestMethod]
    public async Task SanitizesProviderFailuresAndDoesNotTreatLookupFailureAsMissingCustomer()
    {
        _maxio.LookupUnavailable = true;
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await _client.PostAsJsonAsync(Subscribe, Request)).StatusCode);
        Assert.AreEqual(0, _maxio.CustomerPosts);
        _maxio.LookupUnavailable = false;
        _maxio.RejectSubscription = true;
        var response = await _client.PostAsJsonAsync(Subscribe, Request);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private-error"));
        Assert.AreEqual(0, (await AccountAsync()).GetArrayLength());
    }

    private async Task<JsonElement> AccountAsync() => (await _client.GetFromJsonAsync<JsonElement>(Mine)).GetProperty("subscriptions");

    private sealed class MaxioHandler : HttpMessageHandler
    {
        public int CustomerPosts;
        public int SubscriptionPosts;
        public string State = "active";
        public bool RejectSubscription;
        public bool CustomerRace;
        public bool LoseSubscriptionResponse;
        public bool LookupUnavailable;
        private string? _customerReference;
        private string? _subscriptionReference;

        private object Customer => new { id = 42, reference = _customerReference };
        private static object Product(string handle, bool archived = false, bool card = false, string family = "test-family") =>
            new { handle, name = "Monthly", price_in_cents = 1234, interval = 1, interval_unit = "month",
                product_family = new { handle = family }, archived_at = archived ? "2024-01-01T00:00:00Z" : null, require_credit_card = card };
        private object Subscription => new { subscription = new { id = 61, reference = _subscriptionReference, customer = Customer,
            product = Product("monthly"), state = State, currency = "CAD", next_assessment_at = "2030-07-01T00:00:00Z" } };

        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(value) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x")), request.Headers.Authorization?.ToString());
            switch (request.Method.Method, uri.AbsolutePath)
            {
                case ("GET", "/prefix/site.json"):
                    return Json(new { site = new { currency = "CAD" } });
                case ("GET", "/prefix/product_families/handle:test-family/products.json"):
                    return Json(new[] { Product("monthly"), Product("archived", archived: true), Product("card", card: true),
                        Product("other-family", family: "foreign") }.Select(product => new { product }));
                case ("GET", "/prefix/customers/lookup.json"):
                    if (LookupUnavailable) return new(HttpStatusCode.TooManyRequests);
                    return _customerReference != null && uri.Query == $"?reference={_customerReference}"
                        ? Json(new { customer = Customer }) : new(HttpStatusCode.NotFound);
                case ("POST", "/prefix/customers.json"):
                    Interlocked.Increment(ref CustomerPosts);
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken)).GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    _customerReference = customer.GetProperty("reference").GetString();
                    return CustomerRace ? Json(new { errors = new { customer = "duplicate" } }, HttpStatusCode.UnprocessableEntity)
                        : Json(new { customer = Customer });
                case ("GET", "/prefix/customers/42/subscriptions.json"):
                    return Json(_subscriptionReference == null ? Array.Empty<object>() : new[] { Subscription });
                case ("POST", "/prefix/subscriptions.json"):
                    Interlocked.Increment(ref SubscriptionPosts);
                    var enrollment = (await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken)).GetProperty("subscription");
                    Assert.AreEqual(42, enrollment.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("monthly", enrollment.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", enrollment.GetProperty("payment_collection_method").GetString());
                    if (RejectSubscription) return Json(new { errors = new[] { "private-error" } }, HttpStatusCode.UnprocessableEntity);
                    await Task.Delay(40, cancellationToken);
                    _subscriptionReference = enrollment.GetProperty("reference").GetString();
                    if (LoseSubscriptionResponse) throw new HttpRequestException();
                    return Json(Subscription, HttpStatusCode.Created);
                default:
                    throw new InvalidOperationException("Unexpected Maxio operation");
            }
        }
    }
}
