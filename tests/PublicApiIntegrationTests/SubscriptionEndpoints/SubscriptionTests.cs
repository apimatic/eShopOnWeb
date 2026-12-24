using System;
using System.Collections.Generic;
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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private readonly BillingHandler _maxio = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _api = null!;

    [TestInitialize]
    public void Start()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:BaseUrl"] = "https://billing.invalid/prefix",
                ["Maxio:Subdomain"] = null,
                ["Maxio:ProductFamilyHandle"] = "other-family",
                ["Maxio:ApiKey"] = _maxio.Key
            }));
            builder.ConfigureServices(services => services.AddHttpClient(nameof(MaxioClient))
                .ConfigurePrimaryHttpMessageHandler(() => _maxio));
        });
        _api = _app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
    }

    [TestCleanup]
    public void Stop()
    {
        _api.Dispose();
        _app.Dispose();
    }

    private async Task LoginAsync(string username = "demouser@microsoft.com")
    {
        var response = await _api.PostAsJsonAsync("api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var login = await response.Content.ReadFromJsonAsync<JsonElement>();
        _api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.GetProperty("token").GetString());
    }

    private Task<HttpResponseMessage> SubscribeAsync(string handle = "monthly") =>
        _api.PostAsJsonAsync("api/subscriptions", new { productHandle = handle, customerId = 42, email = "ignored@example.org" });

    private async Task<Subscription[]> MineAsync() =>
        (await _api.GetFromJsonAsync<Dictionary<string, Subscription[]>>("api/my-subscriptions"))!["subscriptions"];

    [TestMethod]
    public async Task CookieWithoutBearerCannotAccessAnyBillingRoute()
    {
        await LoginAsync();
        _api.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _api.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _api.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, _maxio.Requests);
    }

    [TestMethod]
    public async Task OnlyAvailableFamilyProductsCanBePurchased()
    {
        await LoginAsync();
        var catalog = await _api.GetFromJsonAsync<Dictionary<string, SubscriptionPlan[]>>("api/subscription-plans");
        Assert.AreEqual(new SubscriptionPlan("monthly", "Monthly", 1375, 1, "month"), catalog!["plans"].Single());
        foreach (var handle in new[] { " ", "archived", "foreign", "card", "not-found" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(handle)).StatusCode);
        Assert.AreEqual(0, _maxio.CustomerWrites);
        Assert.AreEqual(0, _maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task DoubleClickCreatesOnceAndAccountReadsLiveOwnerData()
    {
        await LoginAsync();
        Assert.AreEqual(0, (await MineAsync()).Length);
        Assert.AreEqual(0, _maxio.CustomerWrites);
        var results = await Task.WhenAll(SubscribeAsync(), SubscribeAsync());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, results.Select(r => r.StatusCode).ToArray());
        foreach (var result in results)
        {
            var subscription = (await result.Content.ReadFromJsonAsync<Dictionary<string, Subscription>>())!["subscription"];
            Assert.AreEqual(101L, subscription.Id);
            Assert.AreEqual("active", subscription.State);
            Assert.AreEqual("EUR", subscription.Currency);
            Assert.AreEqual(1299L, subscription.Plan.PriceInCents);
            Assert.AreEqual(DateTimeOffset.Parse("2030-01-01T00:00:00Z"), subscription.NextBillingDate);
        }
        Assert.AreEqual(1, _maxio.CustomerWrites);
        Assert.AreEqual(1, _maxio.SubscriptionWrites);
        _maxio.State = "past_due";
        Assert.AreEqual("past_due", (await MineAsync()).Single().State);
        await LoginAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await MineAsync()).Length);
    }

    [TestMethod]
    public async Task ReconcilesDuplicateCustomerAndLostSubscriptionResponse()
    {
        await LoginAsync();
        _maxio.LoseResponses = true;
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _maxio.CustomerWrites);
        Assert.AreEqual(1, _maxio.SubscriptionWrites);
        Assert.AreEqual(101L, (await MineAsync()).Single().Id);
    }

    [TestMethod]
    public async Task ProviderErrorsDoNotExposePayloadsOrTriggerWrites()
    {
        await LoginAsync();
        _maxio.LookupError = HttpStatusCode.TooManyRequests;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private detail"));
        Assert.AreEqual(0, _maxio.CustomerWrites);
        Assert.AreEqual(0, _maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task MalformedLookupIsNotAMissingCustomer()
    {
        await LoginAsync();
        _maxio.LookupError = HttpStatusCode.OK;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(0, _maxio.CustomerWrites);
    }

    [TestMethod]
    public async Task RejectedEnrollmentDoesNotEchoValidationDetailsOrRetry()
    {
        await LoginAsync();
        _maxio.RejectSignup = true;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private detail"));
        Assert.AreEqual(1, _maxio.SubscriptionWrites);
        Assert.AreEqual(0, (await MineAsync()).Length);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public readonly string Key = Guid.NewGuid().ToString();
        public int Requests, CustomerWrites, SubscriptionWrites;
        public bool LoseResponses, RejectSignup;
        public HttpStatusCode? LookupError;
        public string State = "active";
        private string? _reference;
        private object Customer => new { id = 73, reference = _reference };
        private static object Product(string handle, string family = "other-family", bool archived = false, bool card = false) => new
        {
            name = "Monthly", handle, product_family = new { handle = family }, price_in_cents = 1375,
            interval = 1, interval_unit = "month", require_credit_card = card, archived_at = archived ? "2020-01-01T00:00:00Z" : null
        };
        private object Envelope => new
        {
            subscription = new
            {
                id = 101, customer = Customer, product = Product("monthly"), state = State, currency = "EUR",
                product_price_in_cents = 1299, next_assessment_at = "2030-01-01T00:00:00Z", current_period_ends_at = "2030-02-01T00:00:00Z"
            }
        };

        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(value) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Requests);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(Key + ":x")), request.Headers.Authorization?.ToString());
            Assert.AreEqual("billing.invalid", request.RequestUri!.Host);
            switch (request.Method.Method + " " + request.RequestUri.AbsolutePath)
            {
                case "GET /prefix/product_families/handle:other-family/products.json":
                    return Json(new[] { Product("monthly"), Product("foreign", "elsewhere"), Product("archived", archived: true), Product("card", card: true) }
                        .Select(product => new { product }));
                case "GET /prefix/customers/lookup.json":
                    if (LookupError.HasValue) return Json(new { errors = new[] { "private detail" } }, LookupError.Value);
                    if (_reference == null || request.RequestUri.Query != "?reference=" + _reference)
                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                    return Json(new { customer = Customer });
                case "POST /prefix/customers.json":
                    Interlocked.Increment(ref CustomerWrites);
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(token)).GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    _reference = customer.GetProperty("reference").GetString();
                    Assert.IsFalse(string.IsNullOrEmpty(_reference));
                    if (LoseResponses) return Json(new { errors = new[] { "reference taken" } }, HttpStatusCode.UnprocessableEntity);
                    return Json(new { customer = Customer });
                case "GET /prefix/customers/73/subscriptions.json":
                    return Json(SubscriptionWrites == 0 || RejectSignup ? Array.Empty<object>() : new[] { Envelope });
                case "POST /prefix/subscriptions.json":
                    var subscription = (await request.Content!.ReadFromJsonAsync<JsonElement>(token)).GetProperty("subscription");
                    Assert.AreEqual(73, subscription.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("monthly", subscription.GetProperty("product_handle").GetString());
                    await Task.Delay(30, token);
                    Interlocked.Increment(ref SubscriptionWrites);
                    if (RejectSignup) return Json(new { errors = new[] { "private detail" } }, HttpStatusCode.UnprocessableEntity);
                    if (LoseResponses) throw new HttpRequestException();
                    return Json(Envelope, HttpStatusCode.Created);
                default:
                    throw new InvalidOperationException("Unexpected billing operation");
            }
        }
    }
}
