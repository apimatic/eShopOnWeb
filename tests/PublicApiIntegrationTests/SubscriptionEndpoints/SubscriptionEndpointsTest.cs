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
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private const string Plans = "/api/subscription-plans";
    private const string Subscribe = "/api/subscriptions";
    private const string Mine = "/api/my-subscriptions";
    private readonly BillingHandler _provider = new();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void SetUp()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<MaxioOptions>(options =>
            {
                options.ApiKey = "test-only";
                options.BaseUrl = "https://billing.invalid/prefix";
                options.ProductFamilyHandle = "shop";
            });
            services.AddHttpClient(nameof(MaxioClient)).ConfigurePrimaryHttpMessageHandler(() => _provider);
        }));
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
    }

    [TestCleanup]
    public void CleanUp()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    [TestMethod]
    public async Task RequiresBearerEvenWithIdentityCookie()
    {
        _client.DefaultRequestHeaders.Authorization = null;
        await AuthenticateAsync();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await PostAsync()).StatusCode);
        Assert.AreEqual(0, _provider.Calls);
    }

    [TestMethod]
    public async Task ShowsOnlyAvailablePlansAndRejectsInvalidHandlesBeforeCreatingCustomers()
    {
        var plans = (await _client.GetFromJsonAsync<PlansResponse>(Plans))!.Plans;
        Assert.AreEqual("monthly", plans.Single().Handle);
        Assert.AreEqual("EUR", plans.Single().Currency);
        Assert.AreEqual(1500L, plans.Single().PriceInCents);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await PostAsync(" ")).StatusCode);
        using var malformed = new StringContent("{", Encoding.UTF8, "application/json");
        Assert.AreEqual(HttpStatusCode.BadRequest, (await _client.PostAsync(Subscribe, malformed)).StatusCode);
        foreach (var handle in new[] { "foreign", "archived", "card-only", "missing" })
            Assert.AreEqual(HttpStatusCode.NotFound, (await PostAsync(handle)).StatusCode);
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<SubscriptionsResponse>(Mine))!.Subscriptions.Count);
        Assert.AreEqual(0, _provider.CustomerWrites);
        Assert.AreEqual(0, _provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConcurrentRequestsUseTokenIdentityAndOneEnrollmentThenReadCurrentState()
    {
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await AuthenticateAsync());
        var responses = await Task.WhenAll(PostAsync(), PostAsync());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, responses.Select(r => r.StatusCode).ToArray());
        var created = (await responses[0].Content.ReadFromJsonAsync<SubscribeResponse>())!.Subscription;
        Assert.AreEqual(created, (await responses[1].Content.ReadFromJsonAsync<SubscribeResponse>())!.Subscription);
        Assert.AreEqual(1300L, created.Plan.PriceInCents);
        Assert.AreEqual("active", created.State);
        Assert.AreEqual(DateTimeOffset.Parse("2030-03-01T12:00:00Z"), created.NextBillingAt);
        Assert.AreEqual(1, _provider.CustomerWrites);
        Assert.AreEqual(1, _provider.SubscriptionWrites);
        Assert.AreEqual("demouser@microsoft.com", _provider.Email);

        _provider.State = "past_due";
        var mine = (await _client.GetFromJsonAsync<SubscriptionsResponse>(Mine))!.Subscriptions.Single();
        Assert.AreEqual(created.Id, mine.Id);
        Assert.AreEqual("past_due", mine.State);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<SubscriptionsResponse>(Mine))!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ReconcilesUniqueReferenceRaceAndLostWriteResponseWithoutRetryingPost()
    {
        _provider.Race = true;
        Assert.AreEqual(HttpStatusCode.OK, (await PostAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await PostAsync()).StatusCode);
        Assert.AreEqual(1, _provider.CustomerWrites);
        Assert.AreEqual(1, _provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task DoesNotDiscloseForeignRecordsOrUpstreamErrors()
    {
        _provider.Reject = true;
        var rejected = await PostAsync();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.IsFalse((await rejected.Content.ReadAsStringAsync()).Contains("private detail"));
        _provider.Reject = false;
        _provider.WrongOwner = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await PostAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(1, _provider.CustomerWrites);
    }

    private Task<HttpResponseMessage> PostAsync(string productHandle = "monthly") =>
        _client.PostAsJsonAsync(Subscribe, new { productHandle, customerId = 7, email = "admin@microsoft.com" });

    private async Task<string> AuthenticateAsync()
    {
        var auth = await _client.PostAsJsonAsync("/api/authenticate", new
        {
            username = "demouser@microsoft.com", password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        return (await auth.Content.ReadFromJsonAsync<AuthenticateResponse>())!.Token;
    }

    // Exercise the real HTTP adapter with Maxio-shaped wire data, never the developer's sandbox.
    private class BillingHandler : HttpMessageHandler
    {
        public int Calls, CustomerWrites, SubscriptionWrites;
        public string? Email;
        public string State = "active";
        public bool Race, Reject, WrongOwner;
        private string? _customerRef, _subscriptionRef;
        private object Customer => new { id = 42, reference = _customerRef };
        private static object Product(string handle = "monthly", string family = "shop", bool archived = false, bool card = false) =>
            new { handle, name = "Monthly", price_in_cents = 1500, interval = 1, interval_unit = "month",
                product_family = new { handle = family }, archived_at = archived ? "2024-01-01T00:00:00Z" : null, require_credit_card = card };
        private object Subscription => new { subscription = new
        {
            id = 31, reference = _subscriptionRef, state = State, currency = "EUR", product_price_in_cents = 1300,
            next_assessment_at = "2030-03-01T12:00:00Z", product = Product(),
            customer = WrongOwner ? new { id = 7, reference = "other" } : Customer
        } };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-only:x")), request.Headers.Authorization!.ToString());
            if (request.Method == HttpMethod.Get)
            {
                switch (uri.AbsolutePath)
                {
                    case "/prefix/site.json": return Ok(new { site = new { currency = "EUR" } });
                    case "/prefix/product_families/handle:shop/products.json":
                        return Ok(new[] { Product(), Product("foreign", "other"), Product("archived", archived: true),
                            Product("card-only", card: true) }.Select(product => new { product }));
                    case "/prefix/customers/lookup.json":
                        return _customerRef != null && uri.Query == "?reference=" + _customerRef
                            ? Ok(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                    case "/prefix/subscriptions/lookup.json":
                        return _subscriptionRef != null && uri.Query == "?reference=" + _subscriptionRef
                            ? Ok(Subscription) : new HttpResponseMessage(HttpStatusCode.NotFound);
                    case "/prefix/customers/42/subscriptions.json": return Ok(new[] { Subscription });
                }
            }
            Assert.AreEqual(HttpMethod.Post, request.Method);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            if (uri.AbsolutePath == "/prefix/customers.json")
            {
                Interlocked.Increment(ref CustomerWrites);
                var customer = body.GetProperty("customer");
                _customerRef = customer.GetProperty("reference").GetString();
                Email = customer.GetProperty("email").GetString();
                return Race ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) : Ok(new { customer = Customer });
            }
            Assert.AreEqual("/prefix/subscriptions.json", uri.AbsolutePath);
            Interlocked.Increment(ref SubscriptionWrites);
            var subscription = body.GetProperty("subscription");
            Assert.AreEqual(42, subscription.GetProperty("customer_id").GetInt32());
            Assert.AreEqual("monthly", subscription.GetProperty("product_handle").GetString());
            Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
            if (Reject) return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) { Content = new StringContent("private detail") };
            _subscriptionRef = subscription.GetProperty("reference").GetString();
            if (Race) throw new HttpRequestException("Response lost");
            return Ok(Subscription);
        }

        private static HttpResponseMessage Ok(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
