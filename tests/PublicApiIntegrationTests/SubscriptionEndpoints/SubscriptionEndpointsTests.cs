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
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTests
{
    private readonly BillingHandler _maxio = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public async Task Initialize()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:BaseUrl"] = "https://billing.invalid/prefix",
                ["Maxio:Subdomain"] = "unused",
                ["Maxio:ApiKey"] = "test-only",
                ["Maxio:ProductFamilyHandle"] = "test-family"
            }));
            builder.ConfigureTestServices(services =>
                services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => _maxio));
        });
        _client = _app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var login = await _client.PostAsJsonAsync("api/authenticate", new
        {
            username = "demouser@microsoft.com",
            password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        var auth = await login.Content.ReadFromJsonAsync<JsonElement>();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.GetProperty("token").GetString());
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client.Dispose();
        _app.Dispose();
    }

    private Task<HttpResponseMessage> SubscribeAsync(string handle = "monthly") =>
        _client.PostAsJsonAsync("api/subscriptions", new { productHandle = handle });

    private async Task<JsonElement> MySubscriptionsAsync()
    {
        var result = await _client.GetFromJsonAsync<JsonElement>("api/my-subscriptions");
        return result.GetProperty("subscriptions");
    }

    [TestMethod]
    public async Task AllRoutesRequireBearerEvenWithLoginCookie()
    {
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, _maxio.Requests);
    }

    [TestMethod]
    public async Task ListsOnlyEligibleProductsAndRejectsTamperedRequestsBeforeWriting()
    {
        var result = await _client.GetFromJsonAsync<JsonElement>("api/subscription-plans");
        var plan = result.GetProperty("plans").EnumerateArray().Single();
        Assert.AreEqual("monthly", plan.GetProperty("handle").GetString());
        Assert.AreEqual(1200, plan.GetProperty("priceInCents").GetInt32());
        Assert.AreEqual("CAD", plan.GetProperty("currency").GetString());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(" ")).StatusCode);
        var forged = await _client.PostAsJsonAsync("api/subscriptions", new { productHandle = "monthly", customerId = 9 });
        Assert.AreEqual(HttpStatusCode.BadRequest, forged.StatusCode);
        foreach (var handle in new[] { "archived", "foreign", "card", "unknown" })
            Assert.AreEqual(HttpStatusCode.NotFound, (await SubscribeAsync(handle)).StatusCode);
        Assert.AreEqual(0, _maxio.CustomerPosts);
        Assert.AreEqual(0, _maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOnceAndReadCurrentBillingDataOnlyForOwner()
    {
        Assert.AreEqual(0, (await MySubscriptionsAsync()).GetArrayLength());
        Assert.AreEqual(0, _maxio.CustomerPosts);
        var responses = await Task.WhenAll(SubscribeAsync(), SubscribeAsync(), SubscribeAsync());
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(2, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        foreach (var response in responses)
        {
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            var sub = result.GetProperty("subscription");
            Assert.AreEqual(723, sub.GetProperty("id").GetInt32());
            Assert.AreEqual("active", sub.GetProperty("state").GetString());
            Assert.AreEqual(1100, sub.GetProperty("plan").GetProperty("priceInCents").GetInt32());
            Assert.AreEqual(DateTimeOffset.Parse("2030-04-01T00:00:00Z"), sub.GetProperty("nextBillingDate").GetDateTimeOffset());
        }

        _maxio.State = "past_due";
        var mine = (await MySubscriptionsAsync()).EnumerateArray().Single();
        Assert.AreEqual("past_due", mine.GetProperty("state").GetString());
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(0, (await MySubscriptionsAsync()).GetArrayLength());
        Assert.AreEqual(1, _maxio.CustomerPosts);
        Assert.AreEqual(1, _maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task RecoversCustomerConflictAndLostSignupResponseWithoutReposting()
    {
        _maxio.CustomerConflict = true;
        _maxio.LostResponse = true;
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, (await MySubscriptionsAsync()).GetArrayLength());
        Assert.AreEqual(1, _maxio.CustomerPosts);
        Assert.AreEqual(1, _maxio.SubscriptionPosts);
    }

    [TestMethod]
    [DataRow(401, 502)]
    [DataRow(429, 503)]
    [DataRow(500, 502)]
    public async Task FailedCustomerLookupsNeverTriggerSignup(int upstream, int expected)
    {
        _maxio.LookupFailure = (HttpStatusCode)upstream;
        var response = await SubscribeAsync();
        Assert.AreEqual((HttpStatusCode)expected, response.StatusCode);
        Assert.AreEqual(0, _maxio.CustomerPosts);
        Assert.AreEqual(0, _maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task RejectsMismatchedOwnerAndRedactsProviderErrors()
    {
        _maxio.Reject = true;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private detail"));
        _maxio.Reject = false;
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync()).StatusCode);
        _maxio.WrongOwner = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
    }
}

// An HTTP boundary double. Even when user-secrets are present, no test connects to a real site.
internal sealed class BillingHandler : HttpMessageHandler
{
    private string? _customerReference;
    private string? _subscriptionReference;
    public int Requests;
    public int CustomerPosts;
    public int SubscriptionPosts;
    public string State = "active";
    public bool CustomerConflict;
    public bool LostResponse;
    public bool Reject;
    public bool WrongOwner;
    public HttpStatusCode? LookupFailure;

    private static object Product(string handle, string family = "test-family", bool card = false, string? archived = null) =>
        new
        {
            handle, name = "Monthly", price_in_cents = 1200, interval = 1, interval_unit = "month",
            require_credit_card = card, archived_at = archived, product_family = new { handle = family }
        };

    private object Customer => new { id = 42, reference = _customerReference };
    private object Subscription => new
    {
        subscription = new
        {
            id = 723, customer = WrongOwner ? new { id = 99, reference = "other" } : Customer,
            product = Product("monthly"), state = State, currency = "CAD",
            product_price_in_cents = 1100, next_assessment_at = "2030-04-01T00:00:00Z",
            current_period_ends_at = "2030-05-01T00:00:00Z"
        }
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Interlocked.Increment(ref Requests);
        var uri = request.RequestUri!;
        Assert.AreEqual("billing.invalid", uri.Host);
        Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
        Assert.IsTrue(request.Headers.Authorization?.Parameter == Convert.ToBase64String(Encoding.ASCII.GetBytes("test-only:x")));
        Assert.AreEqual("application/json", request.Headers.Accept.Single().MediaType);
        switch (request.Method.Method + " " + uri.AbsolutePath)
        {
            case "GET /prefix/site.json":
                return Json(new { site = new { currency = "CAD", relationship_invoicing_enabled = true } });
            case "GET /prefix/product_families/handle:test-family/products.json":
                Assert.AreEqual("?page=1&per_page=200", uri.Query);
                return Json(new[]
                {
                    new { product = Product("monthly") }, new { product = Product("foreign", "other") },
                    new { product = Product("card", card: true) },
                    new { product = Product("archived", archived: "2025-01-01T00:00:00Z") }
                });
            case "GET /prefix/customers/lookup.json":
                if (LookupFailure.HasValue)
                    return new HttpResponseMessage(LookupFailure.Value);
                return uri.Query == "?reference=" + _customerReference
                    ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
            case "POST /prefix/customers.json":
                Interlocked.Increment(ref CustomerPosts);
                var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("customer");
                Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                _customerReference = customer.GetProperty("reference").GetString();
                return CustomerConflict
                    ? Json(new { errors = new { customer = "reference taken" } }, HttpStatusCode.UnprocessableEntity)
                    : Json(new { customer = Customer }, HttpStatusCode.Created);
            case "GET /prefix/customers/42/subscriptions.json":
                return Json(_subscriptionReference == null ? Array.Empty<object>() : new[] { Subscription });
            case "POST /prefix/subscriptions.json":
                Interlocked.Increment(ref SubscriptionPosts);
                var sub = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("subscription");
                Assert.AreEqual(42, sub.GetProperty("customer_id").GetInt32());
                Assert.AreEqual("monthly", sub.GetProperty("product_handle").GetString());
                Assert.AreEqual("remittance", sub.GetProperty("payment_collection_method").GetString());
                if (Reject)
                    return Json(new { errors = new[] { "private detail" } }, HttpStatusCode.UnprocessableEntity);

                await Task.Delay(40, ct);
                _subscriptionReference = sub.GetProperty("reference").GetString();
                if (LostResponse)
                    throw new HttpRequestException("response lost");
                return Json(Subscription, HttpStatusCode.Created);
            case "GET /prefix/subscriptions/lookup.json":
                return uri.Query == "?reference=" + _subscriptionReference
                    ? Json(Subscription) : new HttpResponseMessage(HttpStatusCode.NotFound);
            default:
                throw new InvalidOperationException("Unexpected Maxio operation");
        }
    }

    private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = JsonContent.Create(value) };
}
