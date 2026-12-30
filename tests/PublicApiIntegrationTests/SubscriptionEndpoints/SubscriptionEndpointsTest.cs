using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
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
public class SubscriptionEndpointsTest
{
    private readonly BillingHandler _provider = new();
    private WebApplicationFactory<Program> _app = null!;

    [TestInitialize]
    public void Initialize()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.PostConfigure<MaxioOptions>(options =>
                {
                    options.ApiKey = "test-only";
                    options.BaseUrl = "https://billing.example.test/prefix";
                    options.Subdomain = "ignored";
                    options.ProductFamilyHandle = "other-family";
                });
                services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => _provider);
            }));
    }

    [TestCleanup]
    public void Cleanup() => _app.Dispose();

    private HttpClient Client() => _app.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        AllowAutoRedirect = false
    });

    private async Task<HttpClient> SignInAsync(string username = "demouser@microsoft.com")
    {
        var client = Client();
        using var response = await client.PostAsJsonAsync("/api/authenticate",
            new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            result.GetProperty("token").GetString());
        return client;
    }

    private static Task<HttpResponseMessage> SubscribeAsync(HttpClient client) =>
        client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "monthly" });

    [TestMethod]
    public async Task RequiresBearerEvenWithIdentityCookie()
    {
        using var client = await SignInAsync();
        client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync(client)).StatusCode);
        Assert.AreEqual(0, _provider.Requests);
    }

    [TestMethod]
    public async Task ListsEligiblePlansAndRejectsInvalidInputBeforeWriting()
    {
        using var client = await SignInAsync();
        _provider.FullFirstPage = true;
        var result = await client.GetFromJsonAsync<JsonElement>("/api/subscription-plans");
        _provider.FullFirstPage = false;
        var plan = result.GetProperty("plans").EnumerateArray().Single();
        Assert.AreEqual("monthly", plan.GetProperty("handle").GetString());
        Assert.AreEqual(1234, plan.GetProperty("priceInCents").GetInt32());
        Assert.AreEqual("EUR", plan.GetProperty("currency").GetString());

        foreach (var body in new object[] { new { }, new { productHandle = " " },
            new { productHandle = "monthly", userId = "another" }, new { productHandle = "archived" },
            new { productHandle = "foreign" }, new { productHandle = "card" }, new { productHandle = "unknown" } })
        {
            using var response = await client.PostAsJsonAsync("/api/subscriptions", body);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        }
        Assert.AreEqual(0, _provider.CustomerPosts);
        Assert.AreEqual(0, _provider.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOnceAndAccountReadsAreLiveAndIsolated()
    {
        using var client = await SignInAsync();
        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => SubscribeAsync(client)));
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(4, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        foreach (var response in responses)
        {
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            var subscription = result.GetProperty("subscription");
            Assert.AreEqual(91, subscription.GetProperty("id").GetInt32());
            Assert.AreEqual("monthly", subscription.GetProperty("productHandle").GetString());
            Assert.AreEqual(1100, subscription.GetProperty("priceInCents").GetInt32());
            Assert.AreEqual("active", subscription.GetProperty("state").GetString());
            Assert.AreEqual(4, subscription.GetProperty("nextBillingDate").GetDateTimeOffset().Month);
        }

        _provider.State = "past_due";
        var account = await client.GetFromJsonAsync<JsonElement>("/api/my-subscriptions");
        Assert.AreEqual("past_due", account.GetProperty("subscriptions").EnumerateArray().Single()
            .GetProperty("state").GetString());
        using var other = await SignInAsync("admin@microsoft.com");
        var empty = await other.GetFromJsonAsync<JsonElement>("/api/my-subscriptions");
        Assert.AreEqual(0, empty.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(1, _provider.CustomerPosts);
        Assert.AreEqual(1, _provider.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ReconcilesCustomerRaceAndLostSubscriptionResponseWithoutRepeatingWrites()
    {
        _provider.LoseResponses = true;
        using var client = await SignInAsync();
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync(client)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync(client)).StatusCode);
        Assert.AreEqual(1, _provider.CustomerPosts);
        Assert.AreEqual(1, _provider.SubscriptionPosts);
    }

    [TestMethod]
    [DataRow(429, 503)]
    [DataRow(500, 503)]
    [DataRow(200, 502)]
    [DataRow(0, 504)]
    public async Task ReportsRateLimitsOutagesMalformedJsonAndTimeouts(int providerStatus, int expected)
    {
        using var client = await SignInAsync();
        _provider.SiteError = providerStatus;
        using var response = await SubscribeAsync(client);
        Assert.AreEqual(expected, (int)response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private"));
        Assert.AreEqual(0, _provider.CustomerPosts);
    }

    [TestMethod]
    public async Task RejectsSubscriptionsReturnedForAnotherCustomer()
    {
        using var client = await SignInAsync();
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync(client)).StatusCode);
        _provider.OtherCustomer = true;
        using var response = await client.GetAsync("/api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("monthly"));
    }

    [TestMethod]
    public async Task DoesNotExposeBillingErrorsOrTreatLookupFailuresAsMissing()
    {
        using var client = await SignInAsync();
        _provider.FailLookup = true;
        using var lookup = await SubscribeAsync(client);
        Assert.AreEqual(HttpStatusCode.BadGateway, lookup.StatusCode);
        Assert.AreEqual(0, _provider.CustomerPosts);

        _provider.FailLookup = false;
        _provider.RejectSubscription = true;
        using var rejected = await SubscribeAsync(client);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.IsFalse((await rejected.Content.ReadAsStringAsync()).Contains("private"));
        Assert.AreEqual(1, _provider.SubscriptionPosts);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public int Requests;
        public int CustomerPosts;
        public int SubscriptionPosts;
        public string State = "active";
        public bool LoseResponses;
        public bool FailLookup;
        public bool RejectSubscription;
        public bool FullFirstPage;
        public bool OtherCustomer;
        public int? SiteError;
        private string? _reference;
        private bool _enrolled;

        private object Customer => new { id = 77, reference = _reference };
        private static object Product(string handle) => new
        {
            name = "Monthly", handle, price_in_cents = 1234, interval = 1, interval_unit = "month",
            product_family = new { handle = handle == "foreign" ? "another-family" : "other-family" },
            archived_at = handle == "archived" ? "2024-01-01T00:00:00Z" : null,
            require_credit_card = handle == "card"
        };
        private object Subscription => new
        {
            subscription = new
            {
                id = 91, customer = OtherCustomer ? new { id = 88, reference = "other" } : Customer,
                product = Product("monthly"), state = State,
                currency = "EUR", product_price_in_cents = 1100, next_assessment_at = "2027-04-01T11:30:00Z"
            }
        };

        private static HttpResponseMessage Reply(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(body) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Requests);
            Assert.AreEqual("https://billing.example.test", request.RequestUri!.GetLeftPart(UriPartial.Authority));
            Assert.AreEqual("Basic dGVzdC1vbmx5Ong=", request.Headers.Authorization!.ToString());
            var path = request.RequestUri.PathAndQuery;
            if (request.Method == HttpMethod.Get)
            {
                switch (path)
                {
                    case "/prefix/product_families/handle:other-family/products.json?page=1&per_page=200" when FullFirstPage:
                        return Reply(Enumerable.Repeat(new { product = Product("archived") }, 200));
                    case "/prefix/product_families/handle:other-family/products.json?page=2&per_page=200" when FullFirstPage:
                    case "/prefix/product_families/handle:other-family/products.json?page=1&per_page=200":
                        return Reply(new[] { "monthly", "foreign", "archived", "card" }
                            .Select(handle => new { product = Product(handle) }));
                    case "/prefix/site.json":
                        if (SiteError == 0)
                            throw new TaskCanceledException();
                        if (SiteError is int status)
                            return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("private") };
                        return Reply(new { site = new { currency = "EUR", relationship_invoicing_enabled = true } });
                    case "/prefix/customers/77/subscriptions.json":
                        return Reply(_enrolled ? new[] { Subscription } : Array.Empty<object>());
                    case string p when p.StartsWith("/prefix/customers/lookup.json?reference=eshop-"):
                        if (FailLookup)
                            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                        return p == "/prefix/customers/lookup.json?reference=" + _reference
                            ? Reply(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                }
            }

            Assert.AreEqual(HttpMethod.Post, request.Method);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
            await Task.Delay(10, token);
            if (path == "/prefix/customers.json")
            {
                Interlocked.Increment(ref CustomerPosts);
                var customer = body.GetProperty("customer");
                Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                _reference = customer.GetProperty("reference").GetString();
                return LoseResponses
                    ? Reply(new { errors = new { customer = "reference taken" } }, HttpStatusCode.UnprocessableEntity)
                    : Reply(new { customer = Customer });
            }

            Assert.AreEqual("/prefix/subscriptions.json", path);
            Interlocked.Increment(ref SubscriptionPosts);
            var subscription = body.GetProperty("subscription");
            Assert.AreEqual(77, subscription.GetProperty("customer_id").GetInt32());
            Assert.AreEqual("monthly", subscription.GetProperty("product_handle").GetString());
            Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
            Assert.IsFalse(string.IsNullOrWhiteSpace(subscription.GetProperty("reference").GetString()));
            if (RejectSubscription)
                return Reply(new { errors = new[] { "private provider details" } }, HttpStatusCode.UnprocessableEntity);

            _enrolled = true;
            if (LoseResponses)
                throw new HttpRequestException("response lost");
            return Reply(Subscription, HttpStatusCode.Created);
        }
    }
}
