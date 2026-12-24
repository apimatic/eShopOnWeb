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
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private readonly BillingHandler _provider = new();
    private WebApplicationFactory<Program> _app = null!;

    [TestInitialize]
    public void SetUp()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.PostConfigure<MaxioOptions>(options =>
            {
                options.ApiKey = "fixture";
                options.BaseUrl = "https://billing.invalid/prefix";
                options.ProductFamilyHandle = "membership";
                options.Subdomain = null;
            });
            services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => _provider);
        }));
    }

    [TestCleanup]
    public void CleanUp() => _app.Dispose();

    private async Task<HttpClient> SignInAsync(string username = "demouser@microsoft.com")
    {
        var client = _app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), HandleCookies = false
        });
        var response = await client.PostAsJsonAsync("api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var login = await response.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.GetProperty("token").GetString());
        return client;
    }

    [TestMethod]
    public async Task RequiresBearerEvenWithAnIdentityCookie()
    {
        using var client = _app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false
        });
        await client.PostAsJsonAsync("api/authenticate", new { username = "demouser@microsoft.com", password = AuthorizationConstants.DEFAULT_PASSWORD });
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("api/subscriptions", new { })).StatusCode);
        Assert.AreEqual(0, _provider.Calls);
    }

    [TestMethod]
    public async Task OnlyOffersAvailableFamilyPlansAndRejectsInvalidHandlesBeforeCustomerCreation()
    {
        using var client = await SignInAsync();
        var result = await client.GetFromJsonAsync<JsonElement>("api/subscription-plans");
        var plans = result.GetProperty("plans");
        Assert.AreEqual(1, plans.GetArrayLength());
        Assert.AreEqual("annual", plans[0].GetProperty("productHandle").GetString());
        Assert.AreEqual(12345L, plans[0].GetProperty("priceInCents").GetInt64());
        Assert.AreEqual(12, plans[0].GetProperty("interval").GetInt32());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("api/subscriptions", new { productHandle = " " })).StatusCode);
        foreach (var handle in new[] { "foreign", "old", "nonexistent" })
        {
            var response = await client.PostAsJsonAsync("api/subscriptions", new { productHandle = handle });
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        }
        Assert.AreEqual(0, _provider.CustomerPosts);
        Assert.AreEqual(0, _provider.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ConcurrentRequestsReturnTheSameEnrollmentAndOnlyTheOwnerCanSeeIt()
    {
        using var client = await SignInAsync();
        var before = await client.GetFromJsonAsync<JsonElement>("api/my-subscriptions");
        Assert.AreEqual(0, before.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(0, _provider.CustomerPosts);

        var request = new { productHandle = "annual", userId = "other", email = "other@example.org", customerId = 5 };
        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => client.PostAsJsonAsync("api/subscriptions", request)));
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(3, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, _provider.CustomerPosts);
        Assert.AreEqual(1, _provider.SubscriptionPosts);
        var mine = await client.GetFromJsonAsync<JsonElement>("api/my-subscriptions");
        var subscription = mine.GetProperty("subscriptions").EnumerateArray().Single();
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(12345L, subscription.GetProperty("plan").GetProperty("priceInCents").GetInt64());
        Assert.AreEqual(DateTimeOffset.Parse("2030-02-01T00:00:00Z"), subscription.GetProperty("nextBillingAt").GetDateTimeOffset());
        foreach (var response in responses)
        {
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.AreEqual(subscription.GetRawText(), result.GetProperty("subscription").GetRawText());
        }

        using var other = await SignInAsync("admin@microsoft.com");
        var theirs = await other.GetFromJsonAsync<JsonElement>("api/my-subscriptions?userId=" + _provider.Reference);
        Assert.AreEqual(0, theirs.GetProperty("subscriptions").GetArrayLength());
    }

    [TestMethod]
    public async Task RecoversConflictingCustomerAndLostSubscriptionResponseWithoutRepeatingWrites()
    {
        _provider.LoseResponses = true;
        using var client = await SignInAsync();
        var response = await client.PostAsJsonAsync("api/subscriptions", new { productHandle = "annual" });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(83, result.GetProperty("subscription").GetProperty("id").GetInt32());
        Assert.AreEqual(1, _provider.CustomerPosts);
        Assert.AreEqual(1, _provider.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ProviderErrorsAreSanitizedAndRateLimitPausesCalls()
    {
        using var client = await SignInAsync();
        _provider.Error = HttpStatusCode.Unauthorized;
        var response = await client.GetAsync("api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private details"));
        _provider.Error = HttpStatusCode.TooManyRequests;
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("api/subscription-plans")).StatusCode);
        _provider.Error = null;
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(2, _provider.Calls);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public int Calls, CustomerPosts, SubscriptionPosts;
        public string? Reference;
        public bool LoseResponses;
        public HttpStatusCode? Error;
        private bool _enrolled;
        private object Customer => new { id = 42, reference = Reference };
        private static object Product(string handle, string family = "membership", string? archived = null) => new
        {
            handle, name = "Annual", price_in_cents = 12345, interval = 12, interval_unit = "month",
            product_family = new { handle = family }, archived_at = archived
        };
        private object Enrollment => new
        {
            subscription = new
            {
                id = 83, state = "active", product = Product("annual"), customer = Customer, currency = "EUR",
                current_period_ends_at = "2030-02-01T00:00:00Z", next_assessment_at = "2030-01-08T00:00:00Z"
            }
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            Assert.AreEqual("billing.invalid", request.RequestUri!.Host);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("fixture:X")), request.Headers.Authorization!.ToString());
            if (Error.HasValue) return new HttpResponseMessage(Error.Value) { Content = new StringContent("private details") };
            var url = request.RequestUri;
            if (request.Method == HttpMethod.Get)
            {
                switch (url.AbsolutePath)
                {
                    case "/prefix/products.json":
                        var foreign = new { product = Product("foreign", "other") };
                        if (url.Query == "?page=1&per_page=200") return Json(Enumerable.Repeat(foreign, 200));
                        Assert.AreEqual("?page=2&per_page=200", url.Query);
                        return Json(new[] { new { product = Product("old", archived: "2020-01-01T00:00:00Z") }, new { product = Product("annual") } });
                    case "/prefix/customers/lookup.json":
                        return Reference != null && url.Query == "?reference=" + Reference
                            ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                    case "/prefix/customers/42/subscriptions.json":
                        return Json(_enrolled ? new[] { Enrollment } : Array.Empty<object>());
                }
            }

            Assert.AreEqual(HttpMethod.Post, request.Method);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: cancellationToken);
            Assert.IsTrue(Guid.TryParse(body.GetProperty("uniqueness_token").GetString(), out _));
            await Task.Delay(10, cancellationToken);
            if (url.AbsolutePath == "/prefix/customers.json")
            {
                Interlocked.Increment(ref CustomerPosts);
                var customer = body.GetProperty("customer");
                Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                Reference = customer.GetProperty("reference").GetString();
                Assert.IsTrue(Guid.TryParse(Reference, out _));
                return LoseResponses ? new HttpResponseMessage(HttpStatusCode.Conflict) : Json(new { customer = Customer });
            }

            Assert.AreEqual("/prefix/subscriptions.json", url.AbsolutePath);
            var subscription = body.GetProperty("subscription");
            Assert.AreEqual(42, subscription.GetProperty("customer_id").GetInt32());
            Assert.AreEqual("annual", subscription.GetProperty("product_handle").GetString());
            Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
            Interlocked.Increment(ref SubscriptionPosts);
            _enrolled = true;
            if (LoseResponses) throw new HttpRequestException("lost response");
            return Json(Enrollment);
        }

        private static HttpResponseMessage Json(object body) => new() { Content = JsonContent.Create(body) };
    }
}
