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
using Microsoft.eShopWeb.Infrastructure.Services.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    private readonly BillingHandler _provider = new();
    private WebApplicationFactory<Program> _application = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void SetUp()
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<MaxioOptions>(settings =>
                {
                    settings.ApiKey = _provider.Key;
                    settings.Subdomain = "unused";
                    settings.BaseUrl = "https://billing.invalid/prefix";
                    settings.ProductFamilyHandle = "test-family";
                });
                services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => _provider);
            }));
        _client = _application.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
    }

    [TestCleanup]
    public void TearDown()
    {
        _client.Dispose();
        _application.Dispose();
    }

    [TestMethod]
    public async Task RequiresBearerForEveryOperation()
    {
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(0, _provider.Calls);
    }

    [TestMethod]
    public async Task ListsEligiblePlansAndRejectsInvalidSelectionBeforeCreatingCustomer()
    {
        var plans = (await _client.GetFromJsonAsync<JsonElement>("api/subscription-plans")).GetProperty("plans");
        Assert.AreEqual(1, plans.GetArrayLength());
        Assert.AreEqual("monthly", plans[0].GetProperty("handle").GetString());
        Assert.AreEqual(1750, plans[0].GetProperty("priceInCents").GetInt32());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(" ")).StatusCode);
        foreach (var handle in new[] { "retired", "needs-card", "elsewhere", "missing" })
            Assert.AreEqual(HttpStatusCode.NotFound, (await SubscribeAsync(handle)).StatusCode);
        Assert.AreEqual(0, _provider.CustomerPosts);
        Assert.AreEqual(0, _provider.SubscriptionPosts);
    }

    [TestMethod]
    public async Task DoubleClickAndReplayProduceOneSubscriptionAndReadLiveAccountState()
    {
        var results = await Task.WhenAll(SubscribeAsync(), SubscribeAsync());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, results.Select(r => r.StatusCode).ToArray());
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        foreach (var result in results)
        {
            var subscription = (await result.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
            Assert.AreEqual(81, subscription.GetProperty("id").GetInt32());
            Assert.AreEqual("active", subscription.GetProperty("state").GetString());
            Assert.AreEqual(1550, subscription.GetProperty("plan").GetProperty("priceInCents").GetInt32());
            Assert.AreEqual(DateTimeOffset.Parse("2030-02-01T12:00:00Z"), subscription.GetProperty("nextBillingDate").GetDateTimeOffset());
        }
        Assert.AreEqual(1, _provider.CustomerPosts);
        Assert.AreEqual(1, _provider.SubscriptionPosts);
        Assert.AreEqual("demouser@microsoft.com", _provider.Email);
        _provider.State = "past_due";
        var account = await AccountAsync();
        Assert.AreEqual(1, account.GetArrayLength());
        Assert.AreEqual("past_due", account[0].GetProperty("state").GetString());

        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(0, (await AccountAsync()).GetArrayLength());
        Assert.AreEqual(1, _provider.CustomerPosts);
    }

    [TestMethod]
    public async Task ReconcilesCustomerConflictAndLostEnrollmentResponseWithoutRepeatingWrites()
    {
        _provider.SimulateRace = true;
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, (await AccountAsync()).GetArrayLength());
        Assert.AreEqual(1, _provider.CustomerPosts);
        Assert.AreEqual(1, _provider.SubscriptionPosts);
    }

    [TestMethod]
    public async Task RejectsSubscriptionWithMismatchedCustomerInsteadOfDisclosingOrReenrolling()
    {
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync()).StatusCode);
        _provider.SubscriptionCustomerId = 43;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadGateway, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _provider.SubscriptionPosts);
    }

    [TestMethod]
    public async Task SanitizesValidationErrorsAndDoesNotTreatProviderFailureAsMissingCustomer()
    {
        _provider.RejectEnrollment = true;
        var rejected = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.IsFalse((await rejected.Content.ReadAsStringAsync()).Contains("provider detail"));
        _provider.FailLookup = true;
        var unavailable = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
        Assert.AreEqual(1, _provider.CustomerPosts);
        Assert.AreEqual(1, _provider.SubscriptionPosts);
    }

    private Task<HttpResponseMessage> SubscribeAsync(string productHandle = "monthly") =>
        _client.PostAsJsonAsync("api/subscriptions", new { productHandle, email = "other@example.invalid", customerId = 999 });

    private async Task<JsonElement> AccountAsync() =>
        (await _client.GetFromJsonAsync<JsonElement>("api/my-subscriptions?customerId=42")).GetProperty("subscriptions");

    private class BillingHandler : HttpMessageHandler
    {
        internal readonly string Key = Guid.NewGuid().ToString("N");
        internal int Calls, CustomerPosts, SubscriptionPosts;
        internal bool SimulateRace, RejectEnrollment, FailLookup;
        internal string State = "active";
        internal string? Email;
        private string? _reference;
        private bool _enrolled;
        private object Customer => new { id = 42, reference = _reference };
        internal int SubscriptionCustomerId = 42;
        private object Subscription => new
        {
            subscription = new
            {
                id = 81, customer = new { id = SubscriptionCustomerId, reference = _reference },
                product = Product("monthly"), state = State, product_price_in_cents = 1550,
                currency = "EUR", next_assessment_at = "2030-02-01T12:00:00Z", current_period_ends_at = "2030-03-01T12:00:00Z"
            }
        };

        private static object Product(string handle) => new
        {
            handle, name = "Example plan", price_in_cents = 1750, interval = 1, interval_unit = "month",
            product_family = new { handle = handle == "elsewhere" ? "another-family" : "test-family" },
            require_credit_card = handle == "needs-card", archived_at = handle == "retired" ? "2025-01-01T00:00:00Z" : null
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            var auth = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Key}:x"));
            Assert.IsTrue(request.Headers.Authorization?.ToString() == auth);
            Assert.AreEqual("billing.invalid", request.RequestUri!.Host);
            var uri = request.RequestUri;
            switch (request.Method.Method, uri.AbsolutePath)
            {
                case ("GET", "/prefix/product_families/handle:test-family/products.json"):
                    return Json(new[] { "monthly", "needs-card", "retired", "elsewhere" }.Select(h => new { product = Product(h) }));
                case ("GET", "/prefix/customers/lookup.json"):
                    if (FailLookup) return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    return _reference != null && uri.Query == $"?reference={_reference}"
                        ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                case ("POST", "/prefix/customers.json"):
                    Interlocked.Increment(ref CustomerPosts);
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken)).GetProperty("customer");
                    Email = customer.GetProperty("email").GetString();
                    _reference = customer.GetProperty("reference").GetString();
                    Assert.IsFalse(string.IsNullOrWhiteSpace(_reference));
                    return SimulateRace ? Json(new { errors = new { customer = "reference taken" } }, HttpStatusCode.UnprocessableEntity)
                        : Json(new { customer = Customer });
                case ("GET", "/prefix/customers/42/subscriptions.json"):
                    return Json(_enrolled ? new[] { Subscription } : Array.Empty<object>());
                case ("POST", "/prefix/subscriptions.json"):
                    Interlocked.Increment(ref SubscriptionPosts);
                    var sub = (await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken)).GetProperty("subscription");
                    Assert.AreEqual(42, sub.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("monthly", sub.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", sub.GetProperty("payment_collection_method").GetString());
                    Assert.IsFalse(string.IsNullOrWhiteSpace(sub.GetProperty("reference").GetString()));
                    if (RejectEnrollment) return Json(new { errors = new[] { "provider detail" } }, HttpStatusCode.UnprocessableEntity);
                    await Task.Delay(25, cancellationToken);
                    _enrolled = true;
                    if (SimulateRace) throw new HttpRequestException();
                    return Json(Subscription, HttpStatusCode.Created);
                default:
                    throw new InvalidOperationException("Unexpected Maxio operation");
            }
        }

        private static HttpResponseMessage Json(object data, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(data) };
    }
}
