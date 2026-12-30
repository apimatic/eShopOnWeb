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
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private const string Plans = "/api/subscription-plans";
    private const string Subscribe = "/api/subscriptions";
    private const string Mine = "/api/my-subscriptions";
    private readonly FakeMaxio _maxio = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Maxio:BaseUrl"] = "https://billing.invalid/prefix",
                    ["Maxio:Subdomain"] = "unused",
                    ["Maxio:ProductFamilyHandle"] = "members",
                    ["Maxio:ApiKey"] = "test-key"
                }));
            builder.ConfigureServices(services =>
                services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => _maxio));
        });
        _client = _app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client.Dispose();
        _app.Dispose();
    }

    [TestMethod]
    public async Task RequiresBearerEvenWithLoginCookie()
    {
        _client.DefaultRequestHeaders.Authorization = null;
        var login = await _client.PostAsJsonAsync("/api/authenticate",
            new { username = "demouser@microsoft.com", password = AuthorizationConstants.DEFAULT_PASSWORD });
        var token = (await login.Content.ReadFromJsonAsync<AuthenticateResponse>())!.Token;
        Assert.IsFalse(string.IsNullOrEmpty(token));
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await EnrollAsync()).StatusCode);
        Assert.AreEqual(0, _maxio.Requests);

        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.AreEqual(HttpStatusCode.Created, (await EnrollAsync()).StatusCode);
    }

    [TestMethod]
    public async Task ListsEligiblePlansAcrossPagesAndValidatesBeforeWriting()
    {
        var plans = (await _client.GetFromJsonAsync<SubscriptionPlansResponse>(Plans))!.Plans;
        Assert.AreEqual(1, plans.Count);
        Assert.AreEqual(new SubscriptionPlan("gold", "Gold", 875, "CAD", 2, "month"), plans.Single());

        foreach (var body in new[] { "{}", "null", "{", "{\"productHandle\":123}" })
        {
            var result = await _client.PostAsync(Subscribe, new StringContent(body, Encoding.UTF8, "application/json"));
            Assert.AreEqual(HttpStatusCode.BadRequest, result.StatusCode);
        }
        foreach (var handle in new[] { "retired", "foreign", "needs-card", "unknown" })
        {
            var response = await _client.PostAsJsonAsync(Subscribe, new { productHandle = handle });
            Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        }
        Assert.AreEqual(0, _maxio.CustomerWrites);
        Assert.AreEqual(0, _maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task DoubleClickAndRetryReturnTheSameSubscriptionAndReadsAreLiveAndIsolated()
    {
        Assert.AreEqual(0, (await ReadMineAsync()).Count);
        Assert.AreEqual(0, _maxio.CustomerWrites);
        var results = await Task.WhenAll(EnrollAsync(), EnrollAsync());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK },
            results.Select(r => r.StatusCode).ToArray());

        var first = (await results[0].Content.ReadFromJsonAsync<Enrollment>())!;
        var replay = (await results[1].Content.ReadFromJsonAsync<Enrollment>())!;
        Assert.AreNotEqual(first.Created, replay.Created);
        Assert.AreEqual(first.Subscription, replay.Subscription);
        Assert.AreEqual(749L, first.Subscription.Plan.PriceInCents);
        Assert.AreEqual("active", first.Subscription.State);
        Assert.AreEqual(DateTimeOffset.Parse("2030-05-01T00:00:00Z"), first.Subscription.NextBillingDate);
        Assert.AreEqual(HttpStatusCode.OK, (await EnrollAsync()).StatusCode);
        Assert.AreEqual(1, _maxio.CustomerWrites);
        Assert.AreEqual(1, _maxio.SubscriptionWrites);

        _maxio.State = "past_due";
        Assert.AreEqual("past_due", (await ReadMineAsync()).Single().State);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(0, (await ReadMineAsync()).Count);
        Assert.AreEqual(1, _maxio.CustomerWrites);
    }

    [TestMethod]
    public async Task ReconcilesLostRacesByReadingBackTheWinner()
    {
        _maxio.Race = true;
        var response = await EnrollAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadFromJsonAsync<Enrollment>())!.Created);
        Assert.AreEqual(1, _maxio.CustomerWrites);
        Assert.AreEqual(1, _maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task RejectionWithoutAnExistingSubscriptionRemainsAnError()
    {
        _maxio.Rejected = true;
        var response = await EnrollAsync();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.AreEqual(0, (await ReadMineAsync()).Count);
        _maxio.Rejected = false;
        Assert.AreEqual(HttpStatusCode.Created, (await EnrollAsync()).StatusCode);
        Assert.AreEqual(1, _maxio.CustomerWrites);
    }

    [TestMethod]
    public async Task MismatchedOwnerFailsClosedOnReadAndRetry()
    {
        Assert.AreEqual(HttpStatusCode.Created, (await EnrollAsync()).StatusCode);
        _maxio.ForeignOwner = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadGateway, (await EnrollAsync()).StatusCode);
        Assert.AreEqual(1, _maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task LostResponseDoesNotRepeatTheWriteOrExposeTheProviderError()
    {
        _maxio.LostResponse = true;
        var response = await EnrollAsync();
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("sensitive"));
        Assert.AreEqual(HttpStatusCode.OK, (await EnrollAsync()).StatusCode);
        Assert.AreEqual(1, _maxio.SubscriptionWrites);
    }

    private Task<HttpResponseMessage> EnrollAsync() =>
        _client.PostAsJsonAsync(Subscribe, new { productHandle = "gold", customerId = 111, email = "other@example.org" });

    private async Task<IReadOnlyList<Subscription>> ReadMineAsync() =>
        (await _client.GetFromJsonAsync<MySubscriptionsResponse>(Mine))!.Subscriptions;

    private sealed class FakeMaxio : HttpMessageHandler
    {
        private string? _reference;
        public int Requests;
        public int CustomerWrites;
        public int SubscriptionWrites;
        public string State = "active";
        public bool Race;
        public bool LostResponse;
        public bool Rejected;
        public bool ForeignOwner;

        private object Customer => new { id = 42, reference = _reference };
        private static object Product(string handle, string family = "members", bool card = false, string? archived = null) =>
            new { handle, name = "Gold", price_in_cents = 875, interval = 2, interval_unit = "month",
                product_family = new { handle = family }, require_credit_card = card, archived_at = archived };

        private object Subscription => new { subscription = new
        {
            id = 99, customer = ForeignOwner ? new { id = 111, reference = "other" } : Customer,
            product = Product("gold"), product_price_in_cents = 749,
            currency = "CAD", state = State, next_assessment_at = "2030-05-01T00:00:00Z"
        } };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:x")),
                request.Headers.Authorization?.ToString());
            Assert.AreEqual("billing.invalid", request.RequestUri!.Host);
            var path = request.RequestUri.PathAndQuery;
            if (request.Method == HttpMethod.Get)
            {
                const string products = "/prefix/product_families/handle:members/products.json";
                if (path == products + "?page=1&per_page=200&include_archived=false")
                {
                    return Json(Enumerable.Range(0, 200).Select(i => new { product = Product($"card-{i}", card: true) }));
                }
                if (path == products + "?page=2&per_page=200&include_archived=false")
                {
                    return Json(new[] { new { product = Product("foreign", "other") },
                        new { product = Product("retired", archived: "2020-01-01T00:00:00Z") },
                        new { product = Product("needs-card", card: true) }, new { product = Product("gold") } });
                }
                if (path == "/prefix/site.json")
                {
                    return Json(new { site = new { currency = "CAD" } });
                }
                if (path.StartsWith("/prefix/customers/lookup.json?reference="))
                {
                    return _reference != null && path.EndsWith("=" + _reference)
                        ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                }
                if (path == "/prefix/customers/42/subscriptions.json")
                {
                    return Json(SubscriptionWrites > 0 ? new[] { Subscription } : Array.Empty<object>());
                }
            }
            if (request.Method == HttpMethod.Post)
            {
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
                if (path == "/prefix/customers.json")
                {
                    Interlocked.Increment(ref CustomerWrites);
                    var customer = body.GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    _reference = customer.GetProperty("reference").GetString();
                    Assert.IsFalse(string.IsNullOrWhiteSpace(_reference));
                    return Race ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) : Json(new { customer = Customer });
                }
                if (path == "/prefix/subscriptions.json")
                {
                    var subscription = body.GetProperty("subscription");
                    Assert.AreEqual(42, subscription.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("gold", subscription.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                    Assert.IsFalse(string.IsNullOrWhiteSpace(subscription.GetProperty("reference").GetString()));
                    if (Rejected)
                    {
                        return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity);
                    }
                    await Task.Delay(25, ct);
                    Interlocked.Increment(ref SubscriptionWrites);
                    if (LostResponse)
                    {
                        return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("sensitive") };
                    }
                    return Race ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity) : Json(Subscription);
                }
            }
            throw new AssertFailedException($"Unexpected request {request.Method} {path}");
        }

        private static HttpResponseMessage Json(object value) => new() { Content = JsonContent.Create(value) };
    }
}
