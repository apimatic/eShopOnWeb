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
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    private const string Plans = "/api/subscription-plans";
    private const string Enroll = "/api/subscriptions";
    private const string Mine = "/api/my-subscriptions";
    private static readonly object Selection = new { planHandle = "monthly" };

    private readonly BillingHandler _maxio = new();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<MaxioOptions>(options =>
                {
                    options.ApiKey = "fixture-key";
                    options.BaseUrl = "https://billing.invalid/prefix";
                    options.Subdomain = null;
                    options.ProductFamilyHandle = "fixture-family";
                });
                services.AddHttpClient(nameof(MaxioClient)).ConfigurePrimaryHttpMessageHandler(() => _maxio);
            }));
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
        response.EnsureSuccessStatusCode();
        var auth = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(auth!.Result);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
    }

    [TestMethod]
    public async Task RequiresBearerEvenWithIdentityCookie()
    {
        await AuthenticateAsync();
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.PostAsJsonAsync(Enroll, Selection)).StatusCode);
        Assert.AreEqual(0, _maxio.Requests);
    }

    [TestMethod]
    public async Task OnlyAcceptsAvailablePlansAndNeverAcceptsCallerSuppliedIdentity()
    {
        await AuthenticateAsync();
        var plans = await _client.GetFromJsonAsync<ListPlansResponse>(Plans);
        Assert.AreEqual(new SubscriptionPlan("monthly", "Monthly", 1500, 1, "month"), plans!.Plans.Single());

        foreach (var body in new object[] { new { }, new { planHandle = " " }, new { planHandle = "archived" },
            new { planHandle = "other" }, new { planHandle = "card" }, new { planHandle = "monthly", customerId = 42 } })
        {
            Assert.AreEqual(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync(Enroll, body)).StatusCode);
        }

        Assert.AreEqual(0, _maxio.CustomerPosts);
        Assert.AreEqual(0, _maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ConcurrentEnrollmentCreatesOnceAndReadsCurrentAccountState()
    {
        await AuthenticateAsync();
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<ListSubscriptionsResponse>(Mine))!.Subscriptions.Count);
        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => _client.PostAsJsonAsync(Enroll, Selection)));
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(3, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        foreach (var response in responses)
        {
            var data = await response.Content.ReadFromJsonAsync<SubscribeResponse>();
            Assert.AreEqual(new Subscription(77, "monthly", "Monthly", 1300, "EUR", "active", BillingHandler.Next), data!.Subscription);
        }
        Assert.AreEqual(1, _maxio.CustomerPosts);
        Assert.AreEqual(1, _maxio.SubscriptionPosts);

        _maxio.State = "on_hold";
        var mine = await _client.GetFromJsonAsync<ListSubscriptionsResponse>(Mine);
        Assert.AreEqual("on_hold", mine!.Subscriptions.Single().State);
        Assert.IsNull(mine.Subscriptions.Single().NextBillingDate);

        await AuthenticateAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<ListSubscriptionsResponse>(Mine))!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ReconcilesConflictsAndDoesNotRepeatAnAmbiguousWrite()
    {
        await AuthenticateAsync();
        _maxio.CustomerConflict = true;
        _maxio.LoseSubscriptionResponse = true;
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await _client.PostAsJsonAsync(Enroll, Selection)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await _client.PostAsJsonAsync(Enroll, Selection)).StatusCode);
        Assert.AreEqual(1, _maxio.CustomerPosts);
        Assert.AreEqual(1, _maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task RejectedEnrollmentDoesNotInventASubscriptionOrDuplicateTheCustomerOnRetry()
    {
        await AuthenticateAsync();
        _maxio.RejectSubscription = true;
        using var result = await _client.PostAsJsonAsync(Enroll, Selection);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, result.StatusCode);
        Assert.IsFalse((await result.Content.ReadAsStringAsync()).Contains("private detail"));
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<ListSubscriptionsResponse>(Mine))!.Subscriptions.Count);

        _maxio.RejectSubscription = false;
        Assert.AreEqual(HttpStatusCode.Created, (await _client.PostAsJsonAsync(Enroll, Selection)).StatusCode);
        Assert.AreEqual(1, _maxio.CustomerPosts);
        Assert.AreEqual(2, _maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ReconcilesSubscriptionConflictOnlyForConfirmedOwner()
    {
        await AuthenticateAsync();
        _maxio.SubscriptionConflict = true;
        Assert.AreEqual(HttpStatusCode.OK, (await _client.PostAsJsonAsync(Enroll, Selection)).StatusCode);
        _maxio.WrongOwner = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _client.PostAsJsonAsync(Enroll, Selection)).StatusCode);
        Assert.AreEqual(1, _maxio.SubscriptionPosts);
    }

    [TestMethod]
    [DataRow(401, 502)]
    [DataRow(429, 503)]
    [DataRow(500, 502)]
    [DataRow(504, 504)]
    [DataRow(200, 502)]
    public async Task FailsClosedOnInvalidLookupWithoutLeakingDetails(int upstream, int expected)
    {
        await AuthenticateAsync();
        _maxio.LookupError = (HttpStatusCode)upstream;
        using var result = await _client.PostAsJsonAsync(Enroll, Selection);
        Assert.AreEqual(expected, (int)result.StatusCode);
        Assert.IsFalse((await result.Content.ReadAsStringAsync()).Contains("private detail"));
        Assert.AreEqual(0, _maxio.CustomerPosts);
        Assert.AreEqual(0, _maxio.SubscriptionPosts);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public static readonly DateTimeOffset Next = DateTimeOffset.Parse("2031-02-10T18:00:00+03:00");
        public int Requests;
        public int CustomerPosts;
        public int SubscriptionPosts;
        public bool CustomerConflict;
        public bool SubscriptionConflict;
        public bool RejectSubscription;
        public bool LoseSubscriptionResponse;
        public bool WrongOwner;
        public string State = "active";
        public HttpStatusCode? LookupError;
        private string? _reference;
        private bool _enrolled;

        private static object Product(string handle, string family = "fixture-family", bool archived = false, bool card = false) =>
            new
            {
                handle, name = "Monthly", price_in_cents = 1500, interval = 1, interval_unit = "month",
                product_family = new { handle = family }, require_credit_card = card,
                archived_at = archived ? "2020-01-01T00:00:00Z" : null
            };

        private object Customer => new { id = 42, reference = _reference };
        private object SubscriptionEnvelope => new
        {
            subscription = new
            {
                id = 77, customer = WrongOwner ? new { id = 99, reference = "other" } : Customer,
                product = Product("monthly"), product_price_in_cents = 1300, currency = "EUR",
                state = State, next_assessment_at = State == "active" ? Next : (DateTimeOffset?)null
            }
        };

        private static HttpResponseMessage Json(object body, HttpStatusCode code = HttpStatusCode.OK) =>
            new(code) { Content = JsonContent.Create(body) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("fixture-key:x")),
                request.Headers.Authorization!.ToString());

            switch (request.Method.Method + " " + uri.AbsolutePath)
            {
                case "GET /prefix/product_families/handle:fixture-family/products.json":
                    return Json(new[]
                    {
                        new { product = Product("monthly") }, new { product = Product("archived", archived: true) },
                        new { product = Product("other", family: "different") }, new { product = Product("card", card: true) }
                    });
                case "GET /prefix/customers/lookup.json":
                    if (LookupError.HasValue) return Json(new { error = "private detail" }, LookupError.Value);
                    return QueryHelpers.ParseQuery(uri.Query)["reference"].Single() == _reference
                        ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                case "POST /prefix/customers.json":
                    Interlocked.Increment(ref CustomerPosts);
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken)).GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    await Task.Delay(20, cancellationToken);
                    _reference = customer.GetProperty("reference").GetString();
                    Assert.IsFalse(string.IsNullOrWhiteSpace(_reference));
                    return CustomerConflict ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
                        : Json(new { customer = Customer }, HttpStatusCode.Created);
                case "GET /prefix/customers/42/subscriptions.json":
                    return Json(_enrolled ? new[] { SubscriptionEnvelope } : Array.Empty<object>());
                case "POST /prefix/subscriptions.json":
                    Interlocked.Increment(ref SubscriptionPosts);
                    var sub = (await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken)).GetProperty("subscription");
                    Assert.AreEqual(42, sub.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("monthly", sub.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", sub.GetProperty("payment_collection_method").GetString());
                    Assert.IsFalse(string.IsNullOrWhiteSpace(sub.GetProperty("reference").GetString()));
                    if (RejectSubscription) return Json(new { errors = new[] { "private detail" } }, HttpStatusCode.UnprocessableEntity);
                    _enrolled = true;
                    if (LoseSubscriptionResponse) throw new HttpRequestException();
                    return SubscriptionConflict ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
                        : Json(SubscriptionEnvelope, HttpStatusCode.Created);
                default:
                    throw new AssertFailedException("Unexpected billing request");
            }
        }
    }
}
