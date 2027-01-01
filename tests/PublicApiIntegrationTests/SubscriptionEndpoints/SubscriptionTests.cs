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
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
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
    public void Initialize()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder
            .UseSetting("Maxio:BaseUrl", "https://billing.invalid/prefix")
            .UseSetting("Maxio:ProductFamilyHandle", "membership")
            .UseSetting("Maxio:ApiKey", "test-only")
            .ConfigureServices(services => services.AddHttpClient(nameof(MaxioClient))
                .ConfigurePrimaryHttpMessageHandler(() => _billing)));
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private async Task AuthenticateAsync(string username = "demouser@microsoft.com")
    {
        using var response = await _client.PostAsJsonAsync("/api/authenticate",
            new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var auth = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(auth!.Result);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
    }

    private Task<HttpResponseMessage> SubscribeAsync(string productHandle = "weekly") =>
        _client.PostAsJsonAsync("/api/subscriptions", new { productHandle });

    [TestMethod]
    public async Task IdentityCookieAloneCannotAccessBilling()
    {
        await AuthenticateAsync();
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, _billing.Calls);
    }

    [TestMethod]
    public async Task OnlyAvailableFamilyPlansCanBePurchasedAndIdentityCannotBeSupplied()
    {
        await AuthenticateAsync();
        var plans = (await _client.GetFromJsonAsync<PlansResponse>("/api/subscription-plans"))!.Plans;
        Assert.AreEqual("weekly", plans.Single().Handle);
        Assert.AreEqual(750L, plans.Single().PriceInCents);
        Assert.AreEqual("CAD", plans.Single().Currency);

        Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(" ")).StatusCode);
        var forged = await _client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "weekly", customerId = 9 });
        Assert.AreEqual(HttpStatusCode.BadRequest, forged.StatusCode);
        foreach (var handle in new[] { "other-family", "archived", "card", "unknown" })
            Assert.AreEqual(HttpStatusCode.NotFound, (await SubscribeAsync(handle)).StatusCode);
        Assert.AreEqual(0, _billing.CustomerWrites);
        Assert.AreEqual(0, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConcurrentSignupsCreateOnceAndReadLiveDetailsOnlyForTheOwner()
    {
        await AuthenticateAsync();
        const string mine = "/api/my-subscriptions";
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<SubscriptionsResponse>(mine))!.Subscriptions.Count);
        Assert.AreEqual(0, _billing.CustomerWrites);

        var results = await Task.WhenAll(SubscribeAsync(), SubscribeAsync());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK },
            results.Select(r => r.StatusCode).ToArray());
        foreach (var result in results)
        {
            var data = await result.Content.ReadFromJsonAsync<SubscriptionResponse>();
            Assert.AreEqual(81L, data!.Subscription.Id);
            Assert.AreEqual("weekly", data.Subscription.Plan.Handle);
            Assert.AreEqual("active", data.Subscription.State);
        }
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
        Assert.AreNotEqual(_billing.CustomerToken, _billing.SubscriptionToken);

        _billing.State = "past_due";
        var subscription = (await _client.GetFromJsonAsync<SubscriptionsResponse>(mine))!.Subscriptions.Single();
        Assert.AreEqual("past_due", subscription.State);
        Assert.AreEqual(699L, subscription.Plan.PriceInCents);
        Assert.AreEqual(7, subscription.Plan.Interval);
        Assert.AreEqual(DateTimeOffset.Parse("2030-03-04T01:00:00Z"), subscription.NextBillingAt);

        await AuthenticateAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<SubscriptionsResponse>(mine))!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ACustomerMismatchFailsClosed()
    {
        await AuthenticateAsync();
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync()).StatusCode);
        _billing.WrongOwner = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadGateway, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task DuplicateResponseRequiresAConfirmedSubscription()
    {
        await AuthenticateAsync();
        _billing.Conflict = true;
        Assert.AreEqual(HttpStatusCode.Conflict, (await SubscribeAsync()).StatusCode);
        var token = _billing.SubscriptionToken;
        _billing.RecordOnConflict = true;
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(token, _billing.SubscriptionToken);
        Assert.AreEqual(1, _billing.CustomerWrites);
    }

    [TestMethod]
    public async Task ProviderFailuresAreSanitizedAndNeverTreatedAsMissingCustomers()
    {
        await AuthenticateAsync();
        _billing.LookupError = HttpStatusCode.Unauthorized;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private error"));
        _billing.LookupError = HttpStatusCode.TooManyRequests;
        response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsNotNull(response.Headers.RetryAfter);
        Assert.AreEqual(0, _billing.CustomerWrites);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public int Calls;
        public int CustomerWrites;
        public int SubscriptionWrites;
        public string? CustomerToken;
        public string? SubscriptionToken;
        public string State = "active";
        public bool Conflict;
        public bool WrongOwner;
        public bool RecordOnConflict;
        public HttpStatusCode? LookupError;
        private string? _reference;
        private bool _enrolled;

        private static object Product(string handle) => new
        {
            handle, name = "Membership", price_in_cents = 750, interval = 7, interval_unit = "day",
            product_family = new { handle = handle == "other-family" ? "other" : "membership" },
            archived_at = handle == "archived" ? "2020-01-01T00:00:00Z" : null,
            require_credit_card = handle == "card"
        };

        private object Customer => new { id = 51, reference = _reference };
        private object Enrollment => new
        {
            subscription = new
            {
                id = 81, customer = WrongOwner ? new { id = 99, reference = "someone-else" } : Customer,
                product = Product("weekly"), currency = "CAD",
                state = State, product_price_in_cents = 699, next_assessment_at = "2030-03-04T01:00:00Z"
            }
        };

        private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(body) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            Assert.AreEqual("billing.invalid", request.RequestUri!.Host);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-only:x")),
                request.Headers.Authorization?.ToString());
            switch (request.Method.Method, request.RequestUri.AbsolutePath)
            {
                case ("GET", "/prefix/site.json"):
                    return Json(new { site = new { currency = "CAD", relationship_invoicing_enabled = true } });
                case ("GET", "/prefix/product_families/handle:membership/products.json"):
                    return Json(new[] { "weekly", "archived", "other-family", "card" }.Select(handle => new { product = Product(handle) }));
                case ("GET", "/prefix/customers/lookup.json"):
                    if (LookupError.HasValue) return Json(new { errors = "private error" }, LookupError.Value);
                    return _reference != null && request.RequestUri.Query == "?reference=" + _reference
                        ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                case ("POST", "/prefix/customers.json"):
                    Interlocked.Increment(ref CustomerWrites);
                    var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
                    CustomerToken = body.GetProperty("uniqueness_token").GetString();
                    var customer = body.GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    _reference = customer.GetProperty("reference").GetString();
                    return Json(new { customer = Customer });
                case ("GET", "/prefix/customers/51/subscriptions.json"):
                    return Json(_enrolled ? new[] { Enrollment } : Array.Empty<object>());
                case ("POST", "/prefix/subscriptions.json"):
                    Interlocked.Increment(ref SubscriptionWrites);
                    var signup = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
                    SubscriptionToken = signup.GetProperty("uniqueness_token").GetString();
                    var sub = signup.GetProperty("subscription");
                    Assert.AreEqual("weekly", sub.GetProperty("product_handle").GetString());
                    Assert.AreEqual(51, sub.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("remittance", sub.GetProperty("payment_collection_method").GetString());
                    await Task.Delay(20, cancellationToken);
                    _enrolled = !Conflict || RecordOnConflict;
                    return Conflict ? new HttpResponseMessage(HttpStatusCode.Conflict) : Json(Enrollment, HttpStatusCode.Created);
                default:
                    throw new InvalidOperationException("Unexpected billing request");
            }
        }
    }
}
