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
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<MaxioOptions>(options =>
                {
                    options.ApiKey = "test-key";
                    options.BaseUrl = "https://billing.invalid/prefix";
                    options.Subdomain = null;
                    options.ProductFamilyHandle = "books";
                });
                services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => _billing);
            }));
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    [TestMethod]
    public async Task RequiresBearerEvenAfterCookieSignIn()
    {
        await SignInAsync();
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(0, _billing.Requests);
    }

    [TestMethod]
    public async Task OnlyOffersEligibleProductsAndValidatesBeforeWriting()
    {
        await SignInAsync();
        var plans = (await _client.GetFromJsonAsync<JsonElement>("api/subscription-plans")).GetProperty("plans");
        Assert.AreEqual(1, plans.GetArrayLength());
        Assert.AreEqual("weekly", plans[0].GetProperty("handle").GetString());
        Assert.AreEqual(800, plans[0].GetProperty("priceInCents").GetInt32());
        Assert.AreEqual("EUR", plans[0].GetProperty("currency").GetString());

        foreach (var handle in new[] { "", "  ", "foreign", "archived", "requires-card", "unknown" })
        {
            Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(handle)).StatusCode);
        }

        var spoof = await _client.PostAsJsonAsync("api/subscriptions", new { productHandle = "weekly", userId = "other" });
        Assert.AreEqual(HttpStatusCode.BadRequest, spoof.StatusCode);
        Assert.AreEqual(0, _billing.CustomerPosts);
        Assert.AreEqual(0, _billing.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ConcurrentSignupsReuseCustomerAndSubscriptionAndReadCurrentStateForOwnerOnly()
    {
        await SignInAsync();
        Assert.AreEqual(0, (await MineAsync()).GetArrayLength());
        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => SubscribeAsync()));
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(3, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        foreach (var response in responses)
        {
            var subscription = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
            Assert.AreEqual(42, subscription.GetProperty("id").GetInt32());
            Assert.AreEqual(700, subscription.GetProperty("plan").GetProperty("priceInCents").GetInt32());
            Assert.AreEqual("active", subscription.GetProperty("state").GetString());
            Assert.AreEqual(TimeSpan.FromHours(-4), subscription.GetProperty("nextBillingDate").GetDateTimeOffset().Offset);
        }

        Assert.AreEqual(1, _billing.CustomerPosts);
        Assert.AreEqual(1, _billing.SubscriptionPosts);
        _billing.State = "past_due";
        Assert.AreEqual("past_due", (await MineAsync())[0].GetProperty("state").GetString());
        await SignInAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await MineAsync()).GetArrayLength());
    }

    [TestMethod]
    public async Task RecoversFromCustomerAndSubscriptionReferenceRaces()
    {
        await SignInAsync();
        _billing.ConflictAfterWrite = true;
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, (await MineAsync()).GetArrayLength());
        Assert.AreEqual(1, _billing.CustomerPosts);
        Assert.AreEqual(1, _billing.SubscriptionPosts);
    }

    [TestMethod]
    public async Task LostResponseDoesNotRepeatEnrollmentOrLeakProviderDetails()
    {
        await SignInAsync();
        _billing.FailAfterWrite = true;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private details"));
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.CustomerPosts);
        Assert.AreEqual(1, _billing.SubscriptionPosts);
    }

    [TestMethod]
    public async Task FailedCustomerLookupDoesNotCreateACustomer()
    {
        await SignInAsync();
        _billing.LookupFailure = HttpStatusCode.TooManyRequests;
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(0, _billing.CustomerPosts);
        Assert.AreEqual(0, _billing.SubscriptionPosts);
    }

    [TestMethod]
    public async Task RejectsMismatchedOwnershipBeforeReturningDataOrEnrollingAgain()
    {
        await SignInAsync();
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync()).StatusCode);
        _billing.WrongOwner = true;
        var response = await _client.GetAsync("api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("other-account"));
        Assert.AreEqual(HttpStatusCode.BadGateway, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.SubscriptionPosts);
    }

    private async Task SignInAsync(string username = "demouser@microsoft.com")
    {
        var response = await _client.PostAsJsonAsync("api/authenticate",
            new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var auth = await response.Content.ReadFromJsonAsync<JsonElement>();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            auth.GetProperty("token").GetString());
    }

    private Task<HttpResponseMessage> SubscribeAsync(string productHandle = "weekly") =>
        _client.PostAsJsonAsync("api/subscriptions", new { productHandle });

    private async Task<JsonElement> MineAsync() =>
        (await _client.GetFromJsonAsync<JsonElement>("api/my-subscriptions")).GetProperty("subscriptions");

    private sealed class BillingHandler : HttpMessageHandler
    {
        public int Requests;
        public int CustomerPosts;
        public int SubscriptionPosts;
        public string State = "active";
        public bool ConflictAfterWrite;
        public bool FailAfterWrite;
        public bool WrongOwner;
        public HttpStatusCode? LookupFailure;
        private string? _reference;

        private static object Product(string handle = "weekly", string family = "books",
            bool card = false, string? archived = null) => new
        {
            handle, name = "Weekly", product_family = new { handle = family },
            price_in_cents = 800, interval = 7, interval_unit = "day",
            require_credit_card = card, archived_at = archived
        };

        private object Customer => new { id = 17, reference = _reference };
        private object Row => new
        {
            subscription = new
            {
                id = 42, customer = WrongOwner ? new { id = 18, reference = "other-account" } : Customer,
                product = Product(), state = State,
                product_price_in_cents = 700, currency = "EUR", next_assessment_at = "2028-03-12T11:30:00-04:00"
            }
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x")),
                request.Headers.Authorization?.ToString());
            var url = request.RequestUri!;
            Assert.AreEqual("billing.invalid", url.Host);

            switch (request.Method.Method, url.AbsolutePath)
            {
                case ("GET", "/prefix/site.json"):
                    return Json(new { site = new { currency = "EUR" } });
                case ("GET", "/prefix/product_families/handle:books/products.json"):
                    return Json(new[]
                    {
                        new { product = Product() },
                        new { product = Product("foreign", "music") },
                        new { product = Product("archived", archived: "2021-01-01T00:00:00Z") },
                        new { product = Product("requires-card", card: true) }
                    });
                case ("GET", "/prefix/customers/lookup.json"):
                    if (LookupFailure.HasValue)
                    {
                        return new HttpResponseMessage(LookupFailure.Value);
                    }
                    return _reference != null && url.Query == "?reference=" + _reference
                        ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                case ("POST", "/prefix/customers.json"):
                    Interlocked.Increment(ref CustomerPosts);
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    await Task.Delay(15, ct);
                    _reference = customer.GetProperty("reference").GetString();
                    Assert.IsFalse(string.IsNullOrEmpty(_reference));
                    return ConflictAfterWrite ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
                        : Json(new { customer = Customer });
                case ("GET", "/prefix/customers/17/subscriptions.json"):
                    return Json(SubscriptionPosts == 0 ? Array.Empty<object>() : new[] { Row });
                case ("POST", "/prefix/subscriptions.json"):
                    Interlocked.Increment(ref SubscriptionPosts);
                    var sub = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("subscription");
                    Assert.AreEqual(17, sub.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("weekly", sub.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", sub.GetProperty("payment_collection_method").GetString());
                    Assert.IsFalse(string.IsNullOrEmpty(sub.GetProperty("reference").GetString()));
                    if (FailAfterWrite)
                    {
                        return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                            { Content = new StringContent("private details") };
                    }
                    return ConflictAfterWrite ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) : Json(Row);
                default:
                    throw new InvalidOperationException("Unexpected billing request.");
            }
        }

        private static HttpResponseMessage Json(object body) => new() { Content = JsonContent.Create(body) };
    }
}
