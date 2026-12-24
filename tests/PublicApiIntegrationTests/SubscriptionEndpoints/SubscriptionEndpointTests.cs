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
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    private readonly BillingHandler _maxio = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _api = null!;

    [TestInitialize]
    public void Start()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            var identityDb = Guid.NewGuid().ToString();
            services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
            services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase(identityDb));
            services.PostConfigure<MaxioOptions>(options =>
            {
                options.ApiKey = "fixture-key";
                options.Subdomain = "ignored";
                options.BaseUrl = "https://billing.invalid/prefix";
                options.ProductFamilyHandle = "sample-family";
            });
            services.AddHttpClient(nameof(ISubscriptionBilling)).ConfigurePrimaryHttpMessageHandler(() => _maxio);
        }));
        _api = _app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
    }

    [TestCleanup]
    public void Stop() => _app.Dispose();

    private async Task LoginAsync(string name = "demouser")
    {
        var response = await _api.PostAsJsonAsync("api/authenticate", new
        {
            username = name + "@microsoft.com", password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        var auth = await response.Content.ReadFromJsonAsync<JsonElement>();
        _api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.GetProperty("token").GetString());
    }

    private Task<HttpResponseMessage> SubscribeAsync(string productHandle = "monthly") =>
        _api.PostAsJsonAsync("api/subscriptions", new { productHandle });

    private async Task<JsonElement> MineAsync() =>
        (await _api.GetFromJsonAsync<JsonElement>("api/my-subscriptions")).GetProperty("subscriptions");

    [TestMethod]
    public async Task RequiresBearerEvenWithIdentityCookie()
    {
        await LoginAsync();
        _api.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _api.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _api.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, _maxio.Requests);
    }

    [TestMethod]
    public async Task OnlyOffersEligiblePlansAndRejectsSpoofedIdentityBeforeWriting()
    {
        await LoginAsync();
        var plans = (await _api.GetFromJsonAsync<JsonElement>("api/subscription-plans")).GetProperty("plans");
        Assert.AreEqual(1, plans.GetArrayLength());
        Assert.AreEqual(1234, plans[0].GetProperty("priceInCents").GetInt32());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(" ")).StatusCode);
        var spoof = await _api.PostAsJsonAsync("api/subscriptions", new { productHandle = "monthly", customerId = 99 });
        Assert.AreEqual(HttpStatusCode.BadRequest, spoof.StatusCode);
        foreach (var handle in new[] { "archived", "foreign", "needs-card", "unknown" })
            Assert.AreEqual(HttpStatusCode.NotFound, (await SubscribeAsync(handle)).StatusCode);
        Assert.AreEqual(0, _maxio.CustomerWrites);
    }

    [TestMethod]
    public async Task ConcurrentRequestsEnrollOnceAndReadOnlyTheCurrentUsersLiveState()
    {
        await LoginAsync();
        Assert.AreEqual(0, (await MineAsync()).GetArrayLength());
        var results = await Task.WhenAll(SubscribeAsync(), SubscribeAsync());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, results.Select(r => r.StatusCode).ToArray());
        foreach (var result in results)
        {
            var subscription = (await result.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
            Assert.AreEqual(73, subscription.GetProperty("id").GetInt32());
            Assert.AreEqual("active", subscription.GetProperty("state").GetString());
            Assert.AreEqual("monthly", subscription.GetProperty("plan").GetProperty("handle").GetString());
            Assert.AreEqual(1234, subscription.GetProperty("plan").GetProperty("priceInCents").GetInt32());
            Assert.AreEqual(5, subscription.GetProperty("nextBillingDate").GetDateTimeOffset().Day);
        }
        Assert.AreEqual(1, _maxio.CustomerWrites);
        Assert.AreEqual(1, _maxio.SubscriptionWrites);
        _maxio.State = "past_due";
        Assert.AreEqual("past_due", (await MineAsync())[0].GetProperty("state").GetString());
        await LoginAsync("admin");
        Assert.AreEqual(0, (await MineAsync()).GetArrayLength());
    }

    [TestMethod]
    [DataRow(HttpStatusCode.UnprocessableEntity, HttpStatusCode.UnprocessableEntity)]
    [DataRow(HttpStatusCode.TooManyRequests, HttpStatusCode.ServiceUnavailable)]
    public async Task RejectionIsSanitizedAndAllowsAnotherAttempt(HttpStatusCode upstream, HttpStatusCode expected)
    {
        await LoginAsync();
        _maxio.Failure = upstream;
        var response = await SubscribeAsync();
        Assert.AreEqual(expected, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private details"));
        _maxio.Failure = null;
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _maxio.CustomerWrites);
    }

    [TestMethod]
    public async Task RecoversWhenAnotherWriterCreatedTheCustomer()
    {
        await LoginAsync();
        _maxio.CustomerRace = true;
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _maxio.CustomerWrites);
        Assert.AreEqual(1, _maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task AmbiguousFailureIsNotRepostedAndCanBeReconciled()
    {
        await LoginAsync();
        _maxio.Failure = HttpStatusCode.BadGateway;
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await SubscribeAsync()).StatusCode);
        _maxio.State = "active";
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _maxio.SubscriptionWrites);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public int Requests;
        public bool CustomerRace;
        public int CustomerWrites;
        public int SubscriptionWrites;
        public HttpStatusCode? Failure;
        public string? State;
        private string? _reference;
        private object Customer => new { id = 17, reference = _reference };
        private static object Product(string handle, string family = "sample-family", bool card = false, string? archived = null) => new
        {
            product = new { handle, name = "Sample", price_in_cents = 1234, interval = 1, interval_unit = "month",
                product_family = new { handle = family }, require_credit_card = card, archived_at = archived }
        };
        private object Subscription => new
        {
            subscription = new { id = 73, customer = Customer, state = State, currency = "EUR",
                next_assessment_at = "2030-01-05T12:00:00Z", product = JsonSerializer.SerializeToElement(Product("monthly")).GetProperty("product") }
        };

        private static HttpResponseMessage Json(object model, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(model) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("fixture-key:x")), request.Headers.Authorization!.ToString());
            switch (request.Method.Method + " " + uri.AbsolutePath)
            {
                case "GET /prefix/product_families/handle:sample-family/products.json":
                    return Json(new[] { Product("monthly"), Product("archived", archived: "2025-01-01T00:00:00Z"),
                        Product("foreign", "other"), Product("needs-card", card: true) });
                case "GET /prefix/customers/lookup.json":
                    return _reference != null && uri.Query == "?reference=" + _reference
                        ? Json(new { customer = Customer }) : new(HttpStatusCode.NotFound);
                case "POST /prefix/customers.json":
                    Interlocked.Increment(ref CustomerWrites);
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    _reference = customer.GetProperty("reference").GetString();
                    if (CustomerRace) return Json(new { errors = new { customer = "Reference taken" } }, HttpStatusCode.UnprocessableEntity);
                    return Json(new { customer = Customer });
                case "GET /prefix/customers/17/subscriptions.json":
                    return Json(State == null ? Array.Empty<object>() : new[] { Subscription });
                case "POST /prefix/subscriptions.json":
                    Interlocked.Increment(ref SubscriptionWrites);
                    var subscription = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("subscription");
                    Assert.AreEqual(17, subscription.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("monthly", subscription.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                    Assert.IsFalse(string.IsNullOrWhiteSpace(subscription.GetProperty("reference").GetString()));
                    if (Failure.HasValue) return Json(new { errors = new[] { "private details" } }, Failure.Value);
                    State = "active";
                    return Json(Subscription, HttpStatusCode.Created);
                default: throw new InvalidOperationException("Unexpected request: " + uri);
            }
        }
    }
}
