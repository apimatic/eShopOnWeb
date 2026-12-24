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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private readonly BillingHandler _handler = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _http = null!;

    [TestInitialize]
    public void Start()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.PostConfigure<MaxioOptions>(options =>
            {
                options.ApiKey = _handler.TestKey;
                options.BaseUrl = "https://billing.invalid/prefix";
                options.Subdomain = "ignored";
                options.ProductFamilyHandle = "sample-family";
            });
            services.AddHttpClient("Maxio").ConfigurePrimaryHttpMessageHandler(() => _handler);
        }));
        _http = _app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, BaseAddress = new Uri("https://localhost") });
    }

    [TestCleanup]
    public void Stop()
    {
        _http.Dispose();
        _app.Dispose();
    }

    private async Task LoginAsync(string username = "demouser@microsoft.com")
    {
        using var response = await _http.PostAsJsonAsync("api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var login = await response.Content.ReadFromJsonAsync<JsonElement>();
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.GetProperty("token").GetString());
    }

    private Task<HttpResponseMessage> SubscribeAsync(string productHandle = "monthly") =>
        _http.PostAsJsonAsync("api/subscriptions", new { productHandle });

    [TestMethod]
    public async Task RequiresBearerEvenWithLoginCookie()
    {
        await LoginAsync();
        _http.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _http.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _http.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, _handler.Calls);
    }

    [TestMethod]
    public async Task OnlyOffersAvailableFamilyProductsAndRejectsIdentityOverrides()
    {
        await LoginAsync();
        var plans = await _http.GetFromJsonAsync<JsonElement>("api/subscription-plans");
        var plan = plans.GetProperty("plans").EnumerateArray().Single();
        Assert.AreEqual("monthly", plan.GetProperty("productHandle").GetString());
        Assert.AreEqual("CAD", plan.GetProperty("currency").GetString());
        Assert.AreEqual(4550, plan.GetProperty("priceInCents").GetInt32());
        foreach (var handle in new[] { "", " ", "archive", "other", "unknown" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(handle)).StatusCode);
        using var forged = await _http.PostAsJsonAsync("api/subscriptions", new { productHandle = "monthly", customerId = 999 });
        Assert.AreEqual(HttpStatusCode.BadRequest, forged.StatusCode);
        Assert.AreEqual(0, _handler.CustomerWrites);
        Assert.AreEqual(0, _handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOnceAndReadActualBilledPriceAndLiveStateOnlyForOwner()
    {
        await LoginAsync();
        var initial = await _http.GetFromJsonAsync<JsonElement>("api/my-subscriptions");
        Assert.AreEqual(0, initial.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(0, _handler.CustomerWrites);
        var results = await Task.WhenAll(SubscribeAsync(), SubscribeAsync());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, results.Select(r => r.StatusCode).ToArray());
        foreach (var result in results)
        {
            var details = (await result.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription").Deserialize<SubscriptionDetails>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.AreEqual(321L, details.Id);
            Assert.AreEqual(3210L, details.Plan.PriceInCents);
            Assert.AreEqual("active", details.State);
            Assert.AreEqual(DateTimeOffset.Parse("2030-04-10T01:00:00Z"), details.NextBillingAt);
        }
        Assert.AreEqual(1, _handler.CustomerWrites);
        Assert.AreEqual(1, _handler.SubscriptionWrites);
        Assert.AreNotEqual(_handler.CustomerToken, _handler.SubscriptionToken);
        _handler.State = "past_due";
        var own = await _http.GetFromJsonAsync<JsonElement>("api/my-subscriptions");
        Assert.AreEqual("past_due", own.GetProperty("subscriptions")[0].GetProperty("state").GetString());
        await LoginAsync("admin@microsoft.com");
        var other = await _http.GetFromJsonAsync<JsonElement>("api/my-subscriptions");
        Assert.AreEqual(0, other.GetProperty("subscriptions").GetArrayLength());
    }

    [TestMethod]
    [DataRow(409)]
    [DataRow(504)]
    public async Task ReconcilesUncertainWritesWithoutPostingAgain(int failure)
    {
        await LoginAsync();
        _handler.LostResponse = failure;
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _handler.CustomerWrites);
        Assert.AreEqual(1, _handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task DoesNotLeakProviderErrorsOrContinueDuringCooldown()
    {
        await LoginAsync();
        _handler.FailSite = true;
        var response = await _http.GetAsync("api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains(_handler.TestKey));
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _handler.Calls);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public readonly string TestKey = Guid.NewGuid().ToString();
        public int Calls, CustomerWrites, SubscriptionWrites, LostResponse;
        public string? CustomerToken, SubscriptionToken;
        public string State = "active";
        public bool FailSite;
        private string? _owner;
        private bool _enrolled;
        private object Customer => new { id = 17, reference = _owner };
        private static object Product => new
        {
            handle = "monthly", name = "Monthly", price_in_cents = 4550, interval = 1, interval_unit = "month",
            product_family = new { handle = "sample-family" }
        };
        private object Row => new
        {
            subscription = new
            {
                id = 321, customer = Customer, product = Product, product_price_in_cents = 3210, state = State,
                next_assessment_at = "2030-04-10T01:00:00Z", current_period_ends_at = "2030-05-10T01:00:00Z"
            }
        };

        private static HttpResponseMessage Ok(object data) => new(HttpStatusCode.OK) { Content = JsonContent.Create(data) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(TestKey + ":X")), request.Headers.Authorization?.ToString());
            switch ((request.Method.Method, uri.AbsolutePath))
            {
                case ("GET", "/prefix/site.json"):
                    if (FailSite) return new(HttpStatusCode.TooManyRequests) { Content = new StringContent(TestKey) };
                    return Ok(new { site = new { test = true, currency = "CAD", relationship_invoicing_enabled = true } });
                case ("GET", "/prefix/products.json"):
                    var other = new { handle = "other", product_family = new { handle = "different-family" } };
                    var archive = new { handle = "archive", archived_at = "2020-10-12T00:00:00Z", product_family = new { handle = "sample-family" } };
                    return Ok(new object[] { new { product = Product }, new { product = other }, new { product = archive } });
                case ("GET", "/prefix/customers/lookup.json"):
                    Assert.IsTrue(uri.Query.StartsWith("?reference=eshop-"));
                    return uri.Query == "?reference=" + _owner ? Ok(new { customer = Customer }) : new(HttpStatusCode.NotFound);
                case ("POST", "/prefix/customers.json"):
                    CustomerWrites++;
                    var create = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                    CustomerToken = create.GetProperty("uniqueness_token").GetString();
                    _owner = create.GetProperty("customer").GetProperty("reference").GetString();
                    Assert.AreEqual("demouser@microsoft.com", create.GetProperty("customer").GetProperty("email").GetString());
                    if (LostResponse != 0) return new(HttpStatusCode.UnprocessableEntity);
                    return Ok(new { customer = Customer });
                case ("GET", "/prefix/customers/17/subscriptions.json"):
                    return Ok(_enrolled ? new[] { Row } : Array.Empty<object>());
                case ("POST", "/prefix/subscriptions.json"):
                    SubscriptionWrites++;
                    var signup = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                    SubscriptionToken = signup.GetProperty("uniqueness_token").GetString();
                    var input = signup.GetProperty("subscription");
                    Assert.AreEqual(17, input.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("monthly", input.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", input.GetProperty("payment_collection_method").GetString());
                    await Task.Delay(25, ct);
                    _enrolled = true;
                    if (LostResponse == 504) throw new TaskCanceledException();
                    if (LostResponse == 409) return new(HttpStatusCode.Conflict);
                    return new(HttpStatusCode.Created) { Content = JsonContent.Create(Row) };
                default:
                    throw new InvalidOperationException("Unexpected request");
            }
        }
    }
}
