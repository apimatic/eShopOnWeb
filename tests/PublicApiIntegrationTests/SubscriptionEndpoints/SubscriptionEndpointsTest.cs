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
    private readonly BillingHandler _billing = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void SetUp()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<MaxioOptions>(o =>
            {
                o.ApiKey = "test-key";
                o.BaseUrl = "https://billing.invalid/prefix";
                o.ProductFamilyHandle = "alternate-family";
            });
            services.AddHttpClient(nameof(MaxioClient)).ConfigurePrimaryHttpMessageHandler(() => _billing);
        }));
        _client = _app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
    }

    [TestCleanup]
    public void CleanUp()
    {
        _client.Dispose();
        _app.Dispose();
    }

    private async Task LoginAsync(string username = "demouser@microsoft.com")
    {
        using var result = await _client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var login = await result.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(login!.Result);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.Token);
    }

    [TestMethod]
    public async Task RequiresBearerEvenWithIdentityCookie()
    {
        await LoginAsync();
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.PostAsJsonAsync(Subscribe, new { planHandle = "monthly" })).StatusCode);
        Assert.AreEqual(0, _billing.Requests);
    }

    [TestMethod]
    public async Task ListsOnlyAvailablePlansAndValidatesBeforeWriting()
    {
        await LoginAsync();
        var plans = await _client.GetFromJsonAsync<ListPlansResponse>(Plans);
        var plan = plans!.Plans.Single();
        Assert.AreEqual("monthly", plan.Handle);
        Assert.AreEqual(1550L, plan.PriceInCents);
        Assert.AreEqual("CAD", plan.Currency);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync(Subscribe, new { planHandle = " " })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync(Subscribe, new { planHandle = "monthly", customerId = 17 })).StatusCode);
        foreach (var planHandle in new[] { "missing", "archived", "card", "other" })
        {
            Assert.AreEqual(HttpStatusCode.NotFound, (await _client.PostAsJsonAsync(Subscribe, new { planHandle })).StatusCode);
        }
        Assert.AreEqual(0, _billing.CustomerWrites);
        Assert.AreEqual(0, _billing.SubscriptionWrites);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DoubleClickAndReferenceRacesReturnOneEnrollmentAndAccountStateIsLive(bool race)
    {
        _billing.SimulateRace = race;
        await LoginAsync();
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<MySubscriptionsResponse>(Mine))!.Subscriptions.Count);
        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => _client.PostAsJsonAsync(Subscribe, new { planHandle = "monthly" })));
        foreach (var response in results)
        {
            response.EnsureSuccessStatusCode();
            var subscription = (await response.Content.ReadFromJsonAsync<SubscribeResponse>())!.Subscription;
            Assert.AreEqual(42L, subscription.Id);
            Assert.AreEqual("active", subscription.State);
            Assert.AreEqual(1550L, subscription.Plan.PriceInCents);
            Assert.AreEqual(DateTimeOffset.Parse("2030-05-01T00:00:00-04:00"), subscription.NextBillingDate);
        }
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
        _billing.State = "past_due";
        Assert.AreEqual("past_due", (await _client.GetFromJsonAsync<MySubscriptionsResponse>(Mine))!.Subscriptions.Single().State);
        await LoginAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<MySubscriptionsResponse>(Mine))!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ProviderFailureIsNotANewCustomerAndDoesNotExposeResponse()
    {
        await LoginAsync();
        _billing.LookupFails = true;
        var response = await _client.PostAsJsonAsync(Subscribe, new { planHandle = "monthly" });
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private data"));
        Assert.AreEqual(0, _billing.CustomerWrites);
    }

    [TestMethod]
    public async Task RetryAfterLostCreateResponseRecoversEnrollmentWithoutReposting()
    {
        await LoginAsync();
        _billing.LoseCreateResponse = true;
        var request = new { planHandle = "monthly" };
        var first = await _client.PostAsJsonAsync(Subscribe, request);
        Assert.AreEqual(HttpStatusCode.GatewayTimeout, first.StatusCode);
        var retry = await _client.PostAsJsonAsync(Subscribe, request);
        retry.EnsureSuccessStatusCode();
        Assert.AreEqual(42L, (await retry.Content.ReadFromJsonAsync<SubscribeResponse>())!.Subscription.Id);
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public bool LoseCreateResponse { get; set; }
        public bool LookupFails { get; set; }
        public bool SimulateRace { get; set; }
        public string State { get; set; } = "active";
        public int Requests;
        public int CustomerWrites;
        public int SubscriptionWrites;
        private string? _customerReference;
        private string? _subscriptionReference;

        private static object Product(string handle = "monthly", string family = "alternate-family") => new
        {
            handle, name = "Monthly", price_in_cents = 1550, interval = 1, interval_unit = "month",
            product_family = new { handle = family }, require_credit_card = handle == "card",
            archived_at = handle == "archived" ? "2020-01-01T00:00:00Z" : null
        };
        private object Customer => new { id = 17, reference = _customerReference };
        private object Enrollment => new
        {
            subscription = new
            {
                id = 42, reference = _subscriptionReference, customer = Customer, product = Product(),
                state = State, currency = "CAD", next_assessment_at = "2030-05-01T00:00:00-04:00"
            }
        };

        private static HttpResponseMessage Reply(object data, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(data) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            Assert.AreEqual("billing.invalid", request.RequestUri!.Host);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:X")), request.Headers.Authorization?.ToString());
            var path = request.RequestUri.PathAndQuery;
            switch (request.Method.Method, path)
            {
                case ("GET", "/prefix/site.json"):
                    return Reply(new { site = new { currency = "CAD", relationship_invoicing_enabled = true } });
                case ("GET", "/prefix/product_families/handle:alternate-family/products.json?page=1&per_page=200"):
                    return Reply(new[] { Product(), Product("archived"), Product("card"), Product("other", "unrelated") }.Select(product => new { product }));
                case ("GET", _) when path.StartsWith("/prefix/customers/lookup.json?reference=eshop-"):
                    if (LookupFails) return Reply("private data", HttpStatusCode.TooManyRequests);
                    return path.Split('=')[1] == _customerReference ? Reply(new { customer = Customer }) : new(HttpStatusCode.NotFound);
                case ("POST", "/prefix/customers.json"):
                    Interlocked.Increment(ref CustomerWrites);
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken)).GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    _customerReference = customer.GetProperty("reference").GetString();
                    return SimulateRace ? new(HttpStatusCode.UnprocessableEntity) : Reply(new { customer = Customer }, HttpStatusCode.Created);
                case ("GET", "/prefix/customers/17/subscriptions.json"):
                    return Reply(_subscriptionReference == null ? Array.Empty<object>() : new[] { Enrollment });
                case ("POST", "/prefix/subscriptions.json"):
                    Interlocked.Increment(ref SubscriptionWrites);
                    var signup = (await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken)).GetProperty("subscription");
                    Assert.AreEqual(17, signup.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("monthly", signup.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", signup.GetProperty("payment_collection_method").GetString());
                    _subscriptionReference = signup.GetProperty("reference").GetString();
                    if (LoseCreateResponse) throw new TaskCanceledException();
                    return SimulateRace ? new(HttpStatusCode.UnprocessableEntity) : Reply(Enrollment, HttpStatusCode.Created);
                default:
                    throw new InvalidOperationException("Unexpected billing request");
            }
        }
    }
}
