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
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private readonly BillingHandler _provider = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void SetUp()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:ApiKey"] = "test-key",
                ["Maxio:Subdomain"] = "unused",
                ["Maxio:BaseUrl"] = "https://billing.invalid/prefix",
                ["Maxio:ProductFamilyHandle"] = "test-family"
            }));
            builder.ConfigureTestServices(services => services.AddHttpClient(nameof(MaxioClient))
                .ConfigurePrimaryHttpMessageHandler(() => _provider));
        });
        _client = ProgramTest.CreateClient(_app);
    }

    [TestCleanup]
    public void CleanUp() => _app.Dispose();

    private async Task LoginAsync(string username = "demouser@microsoft.com")
    {
        var result = await _client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var auth = await result.Content.ReadFromJsonAsync<JsonElement>();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.GetProperty("token").GetString());
    }

    private Task<HttpResponseMessage> EnrollAsync(string handle = "annual") => _client.PostAsJsonAsync("/api/subscriptions",
        new { productHandle = handle, customerId = 999, userId = "someone-else", email = "spoof@example.org" });

    [TestMethod]
    public async Task OnlyBearerTokensAuthorizeBilling()
    {
        await LoginAsync();
        _client.DefaultRequestHeaders.Authorization = null; // Authenticate also issued a cookie.
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await EnrollAsync()).StatusCode);
        Assert.AreEqual(0, _provider.Calls);
    }

    [TestMethod]
    public async Task OnlyAvailableFamilyPlansCanBePurchased()
    {
        await LoginAsync();
        var plans = (await _client.GetFromJsonAsync<JsonElement>("/api/subscription-plans")).GetProperty("plans");
        Assert.AreEqual(1, plans.GetArrayLength());
        Assert.AreEqual("annual", plans[0].GetProperty("productHandle").GetString());
        Assert.AreEqual(4200, plans[0].GetProperty("priceInCents").GetInt32());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await EnrollAsync(" ")).StatusCode);
        foreach (var handle in new[] { "foreign", "archived", "card", "unknown" })
            Assert.AreEqual(HttpStatusCode.NotFound, (await EnrollAsync(handle)).StatusCode);
        Assert.AreEqual(0, _provider.Writes);
    }

    [TestMethod]
    public async Task ConcurrentAndRepeatedEnrollmentReturnsOneLiveSubscriptionForCallerOnly()
    {
        await LoginAsync();
        Assert.AreEqual(0, (await ReadAccountAsync()).GetArrayLength());
        var results = await Task.WhenAll(EnrollAsync(), EnrollAsync(), EnrollAsync());
        Assert.AreEqual(1, results.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(2, results.Count(r => r.StatusCode == HttpStatusCode.OK));
        foreach (var result in results)
        {
            var subscription = (await result.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
            Assert.AreEqual(36, subscription.GetProperty("id").GetInt32());
            Assert.AreEqual(3900, subscription.GetProperty("plan").GetProperty("priceInCents").GetInt32());
            Assert.AreEqual("active", subscription.GetProperty("state").GetString());
            Assert.AreEqual("EUR", subscription.GetProperty("currency").GetString());
            Assert.AreEqual(DateTimeOffset.Parse("2031-02-03T12:34:56+02:00"), subscription.GetProperty("nextBillingDate").GetDateTimeOffset());
        }
        _provider.State = "past_due";
        var account = await ReadAccountAsync();
        Assert.AreEqual(1, account.GetArrayLength());
        Assert.AreEqual("past_due", account[0].GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.OK, (await EnrollAsync()).StatusCode);
        await LoginAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await ReadAccountAsync()).GetArrayLength());
        Assert.AreEqual(2, _provider.Writes);
    }

    [TestMethod]
    public async Task LostCreateResponseIsReconciledWithoutReposting()
    {
        await LoginAsync();
        _provider.LoseResponse = true;
        Assert.AreEqual(HttpStatusCode.OK, (await EnrollAsync()).StatusCode);
        Assert.AreEqual(2, _provider.Writes);
        Assert.AreEqual(1, (await ReadAccountAsync()).GetArrayLength());
    }

    [TestMethod]
    public async Task RejectionIsSanitizedAndRetryReusesCustomer()
    {
        await LoginAsync();
        _provider.Reject = true;
        var result = await EnrollAsync();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, result.StatusCode);
        Assert.IsFalse((await result.Content.ReadAsStringAsync()).Contains("private"));
        _provider.Reject = false;
        Assert.AreEqual(HttpStatusCode.Created, (await EnrollAsync()).StatusCode);
        Assert.AreEqual(3, _provider.Writes);
    }

    [TestMethod]
    public async Task FailedLookupDoesNotCreateCustomer()
    {
        await LoginAsync();
        _provider.FailLookup = true;
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await EnrollAsync()).StatusCode);
        Assert.AreEqual(0, _provider.Writes);
    }

    private async Task<JsonElement> ReadAccountAsync() =>
        (await _client.GetFromJsonAsync<JsonElement>("/api/my-subscriptions")).GetProperty("subscriptions");

    private sealed class BillingHandler : HttpMessageHandler
    {
        public int Calls;
        public int Writes;
        public bool FailLookup;
        public bool Reject;
        public bool LoseResponse;
        public string State = "active";
        private string? _reference;
        private bool _enrolled;
        private object Customer => new { id = 17, reference = _reference };
        private static object Product(string handle, string family = "test-family", bool card = false, string? archived = null) =>
            new { name = "Annual", handle, price_in_cents = 4200, interval = 12, interval_unit = "month",
                product_family = new { handle = family }, require_credit_card = card, archived_at = archived };
        private object Subscription => new { subscription = new { id = 36, customer = Customer, product = Product("annual"),
            product_price_in_cents = 3900, state = State, currency = "EUR", next_assessment_at = "2031-02-03T12:34:56+02:00" } };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            Assert.IsTrue(request.RequestUri!.Host == "billing.invalid");
            Assert.IsTrue(request.Headers.Authorization?.ToString() == "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x")));
            if (request.Method == HttpMethod.Post) Interlocked.Increment(ref Writes);
            switch (request.Method.Method + " " + request.RequestUri.AbsolutePath)
            {
                case "GET /prefix/product_families/handle:test-family/products.json":
                    return Json(new[] { Product("annual"), Product("foreign", "other"), Product("card", card: true),
                        Product("archived", archived: "2020-01-01T00:00:00Z") }.Select(product => new { product }));
                case "GET /prefix/customers/lookup.json":
                    if (FailLookup) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    return _reference != null && request.RequestUri.Query == "?reference=" + _reference
                        ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                case "POST /prefix/customers.json":
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    await Task.Delay(30, ct);
                    _reference = customer.GetProperty("reference").GetString();
                    return Json(new { customer = Customer });
                case "GET /prefix/customers/17/subscriptions.json":
                    return Json(_enrolled ? new[] { Subscription } : Array.Empty<object>());
                case "POST /prefix/subscriptions.json":
                    var signup = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("subscription");
                    Assert.AreEqual(17, signup.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("annual", signup.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", signup.GetProperty("payment_collection_method").GetString());
                    Assert.IsFalse(string.IsNullOrWhiteSpace(signup.GetProperty("reference").GetString()));
                    if (Reject) return Json(new { errors = new[] { "private" } }, HttpStatusCode.UnprocessableEntity);
                    await Task.Delay(30, ct);
                    _enrolled = true;
                    if (LoseResponse) throw new HttpRequestException("private");
                    return Json(Subscription, HttpStatusCode.Created);
                default: throw new InvalidOperationException("Unexpected Maxio request");
            }
        }

        private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(body) };
    }
}
