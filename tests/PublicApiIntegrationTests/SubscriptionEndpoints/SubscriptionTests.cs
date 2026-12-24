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
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private const string Plans = "/api/subscription-plans";
    private const string Subscribe = "/api/subscriptions";
    private const string Mine = "/api/my-subscriptions";
    private readonly BillingHandler _provider = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Start()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Maxio:ApiKey", "fixture-key");
            builder.UseSetting("Maxio:BaseUrl", "https://provider.invalid/path");
            builder.UseSetting("Maxio:ProductFamilyHandle", "other-family");
            builder.ConfigureServices(services =>
            {
                var database = Guid.NewGuid().ToString();
                services.AddScoped(_ => new DbContextOptionsBuilder<AppIdentityDbContext>()
                    .UseInMemoryDatabase(database).Options);
                services.AddHttpClient(nameof(MaxioClient)).ConfigurePrimaryHttpMessageHandler(() => _provider);
            });
        });
        _client = _app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
    }

    [TestCleanup]
    public void Stop()
    {
        _client.Dispose();
        _app.Dispose();
    }

    [TestMethod]
    public async Task RequiresBearerOnEveryRoute()
    {
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Signup()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(0, _provider.Requests);
    }

    [TestMethod]
    public async Task ListsOnlyEligibleFamilyPlansAndRejectsOthersBeforeCreatingCustomer()
    {
        var catalog = await _client.GetFromJsonAsync<SubscriptionCatalog>(Plans);
        Assert.AreEqual("CAD", catalog!.Currency);
        Assert.AreEqual(new SubscriptionPlan("monthly", "Monthly", 1250, 1, "month"), catalog.Plans.Single());
        foreach (var handle in new[] { "", "archived", "requires-card", "wrong-family", "missing" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await _client.PostAsJsonAsync(Subscribe, new { productHandle = handle })).StatusCode);
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<MySubscriptionsResponse>(Mine))!.Subscriptions.Count);
        Assert.AreEqual(0, _provider.CustomerPosts);
        Assert.AreEqual(0, _provider.SubscriptionPosts);
    }

    [TestMethod]
    public async Task DoubleClickReusesEnrollmentAndReadsLiveUserScopedState()
    {
        var auth = await _client.PostAsJsonAsync("/api/authenticate", new
        {
            username = "demouser@microsoft.com", password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        var token = (await auth.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var results = await Task.WhenAll(Signup(), Signup());
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, results.Select(r => r.StatusCode).ToArray());
        foreach (var result in results)
        {
            var body = await result.Content.ReadFromJsonAsync<SignupResult>();
            Assert.AreEqual(42L, body!.Subscription.Id);
            Assert.AreEqual(result.StatusCode == HttpStatusCode.Created, body.Created);
        }
        Assert.AreEqual(1, _provider.CustomerPosts);
        Assert.AreEqual(1, _provider.SubscriptionPosts);
        _provider.State = "past_due";
        var mine = (await _client.GetFromJsonAsync<MySubscriptionsResponse>(Mine))!.Subscriptions.Single();
        Assert.AreEqual("past_due", mine.State);
        Assert.AreEqual(990L, mine.Plan.PriceInCents);
        Assert.AreEqual(DateTimeOffset.Parse("2031-02-15T10:00:00Z"), mine.NextBillingDate);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<MySubscriptionsResponse>(Mine))!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task LostResponseNeverRepostsAndReconcilesWhenVisible()
    {
        _provider.LoseResponse = true;
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await Signup()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await Signup()).StatusCode);
        _provider.Visible = true;
        Assert.AreEqual(HttpStatusCode.OK, (await Signup()).StatusCode);
        Assert.AreEqual(1, _provider.SubscriptionPosts);
    }

    [TestMethod]
    public async Task DeclinedRateLimitedRequestCanBeRetried()
    {
        _provider.Throttle = true;
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await Signup()).StatusCode);
        _provider.Throttle = false;
        Assert.AreEqual(HttpStatusCode.Created, (await Signup()).StatusCode);
        Assert.AreEqual(1, _provider.CustomerPosts);
        Assert.AreEqual(2, _provider.SubscriptionPosts);
    }

    [TestMethod]
    public async Task FailsClosedWhenCustomerLookupReturnsAnotherAccount()
    {
        Assert.AreEqual(HttpStatusCode.Created, (await Signup()).StatusCode);
        _provider.WrongCustomer = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadGateway, (await Signup()).StatusCode);
        Assert.AreEqual(1, _provider.SubscriptionPosts);
    }

    [TestMethod]
    public async Task HandlesCustomerRaceAndAllowsRetryAfterDefinitiveRejection()
    {
        _provider.CustomerRace = true;
        _provider.Reject = true;
        var result = await Signup();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, result.StatusCode);
        Assert.IsFalse((await result.Content.ReadAsStringAsync()).Contains("private"));
        _provider.Reject = false;
        Assert.AreEqual(HttpStatusCode.Created, (await Signup()).StatusCode);
        Assert.AreEqual(1, _provider.CustomerPosts);
        Assert.AreEqual(2, _provider.SubscriptionPosts);
    }

    private Task<HttpResponseMessage> Signup() => _client.PostAsJsonAsync(Subscribe,
        new { productHandle = "monthly", customerId = 999, userId = "somebody-else", email = "ignored@example.org" });

    private sealed class BillingHandler : HttpMessageHandler
    {
        public int Requests, CustomerPosts, SubscriptionPosts;
        public bool Reject, CustomerRace, LoseResponse, Visible, Throttle, WrongCustomer;
        public string State = "active";
        private string? _reference;
        private object Customer => new { id = 71, reference = WrongCustomer ? "wrong" : _reference };
        private static object Product => new { handle = "monthly", name = "Monthly", interval = 1, interval_unit = "month", price_in_cents = 1250 };
        private object Subscription => new
        {
            subscription = new
            {
                id = 42, customer = Customer, product = Product, product_price_in_cents = 990, currency = "CAD", state = State,
                next_assessment_at = "2031-02-15T10:00:00Z", current_period_ends_at = "2031-03-15T10:00:00Z"
            }
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            Assert.AreEqual("https://provider.invalid", request.RequestUri!.GetLeftPart(UriPartial.Authority));
            var expectedAuth = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("fixture-key:x"));
            Assert.IsTrue(expectedAuth == request.Headers.Authorization?.ToString());
            switch (request.Method.Method, request.RequestUri.AbsolutePath)
            {
                case ("GET", "/path/site.json"):
                    return Json(new { site = new { currency = "CAD", relationship_invoicing_enabled = true } });
                case ("GET", "/path/product_families/handle:other-family/products.json"):
                    return Json(new object[]
                    {
                        new { product = Product },
                        new { product = new { handle = "archived", archived_at = "2020-01-01T00:00:00Z" } },
                        new { product = new { handle = "requires-card", require_credit_card = true } },
                        new { product = new { handle = "wrong-family", product_family = new { handle = "elsewhere" } } }
                    });
                case ("GET", "/path/customers/lookup.json"):
                    return _reference != null && request.RequestUri.Query == "?reference=" + _reference
                        ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                case ("POST", "/path/customers.json"):
                    CustomerPosts++;
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("customer");
                    _reference = customer.GetProperty("reference").GetString();
                    Assert.IsTrue(Guid.TryParse(_reference!["eshop-".Length..], out _));
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    return CustomerRace ? Json(new { errors = new { customer = "duplicate" } }, HttpStatusCode.UnprocessableEntity)
                        : Json(new { customer = Customer });
                case ("GET", "/path/customers/71/subscriptions.json"):
                    return Json(Visible ? new[] { Subscription } : Array.Empty<object>());
                case ("POST", "/path/subscriptions.json"):
                    SubscriptionPosts++;
                    var signup = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("subscription");
                    Assert.AreEqual(71, signup.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("monthly", signup.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", signup.GetProperty("payment_collection_method").GetString());
                    Assert.IsFalse(string.IsNullOrWhiteSpace(signup.GetProperty("reference").GetString()));
                    if (Reject) return Json(new { errors = new[] { "private" } }, HttpStatusCode.UnprocessableEntity);
                    if (Throttle) return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    if (LoseResponse) throw new HttpRequestException();
                    Visible = true;
                    return Json(Subscription, HttpStatusCode.Created);
                default: throw new AssertFailedException("Unexpected billing request");
            }
        }

        private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(body) };
    }
}
