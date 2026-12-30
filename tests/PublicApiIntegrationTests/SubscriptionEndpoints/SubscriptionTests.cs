using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private readonly BillingStub _provider = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        var database = Guid.NewGuid().ToString();
        _app = ProgramTest.CreateFactory().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase(database));
                services.AddHttpClient(nameof(MaxioAdvancedBillingClient))
                    .ConfigurePrimaryHttpMessageHandler(() => _provider);
            }));
        _client = _app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), HandleCookies = false
        });
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client?.Dispose();
        _app?.Dispose();
    }

    private async Task SignInAsync(string username = "demouser@microsoft.com")
    {
        var response = await _client.PostAsJsonAsync("/api/authenticate",
            new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var login = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(login!.Result);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.Token);
    }

    private Task<HttpResponseMessage> SubscribeAsync(string handle = "silver") =>
        _client.PostAsJsonAsync("/api/subscriptions", new { planHandle = handle });

    [TestMethod]
    public async Task RequiresBearerOnEveryRoute()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(0, _provider.Calls);
    }

    [TestMethod]
    public async Task CatalogAndEnrollmentShareTheSameAllowList()
    {
        await SignInAsync();
        var response = await _client.GetFromJsonAsync<PlansResponse>("/api/subscription-plans");
        Assert.AreEqual("silver", response!.Plans.Single().Handle);
        Assert.AreEqual(7500L, response.Plans.Single().PriceInCents);
        foreach (var invalid in new[] { "foreign", "retired", "card", "unknown", " " })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(invalid)).StatusCode);
        var forged = await _client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "silver", userId = "other" });
        Assert.AreEqual(HttpStatusCode.BadRequest, forged.StatusCode);
        Assert.AreEqual(0, _provider.CustomerWrites);
        Assert.AreEqual(0, _provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ReadsBeyondFirstPageAndRejectsTruncatedCatalog()
    {
        await SignInAsync();
        _provider.FullPages = 1;
        var response = await _client.GetFromJsonAsync<PlansResponse>("/api/subscription-plans");
        Assert.AreEqual("silver", response!.Plans.Single().Handle);
        Assert.AreEqual(2, _provider.Calls);
        _provider.FullPages = 50;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(52, _provider.Calls);
        Assert.AreEqual(0, _provider.CustomerWrites);
    }

    [TestMethod]
    public async Task ReconcilesDroppedCustomerAndSubscriptionResponses()
    {
        await SignInAsync();
        _provider.DropAfterCommit = true;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var summary = await response.Content.ReadFromJsonAsync<SubscriptionDto>();
        Assert.AreEqual(73, summary!.Id);
        Assert.AreEqual(6900L, summary.Plan.PriceInCents);
        Assert.AreEqual("active", summary.State);
        Assert.AreEqual("EUR", summary.Currency);
        Assert.AreEqual(DateTimeOffset.Parse("2030-01-01T00:00:00Z"), summary.NextBillingDate);

        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        Assert.AreEqual(2, await db.BillingClaims.CountAsync(c => c.ProviderId != null));
        db.BillingClaims.RemoveRange(db.BillingClaims);
        await db.SaveChangesAsync();
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _provider.CustomerWrites);
        Assert.AreEqual(1, _provider.SubscriptionWrites);

        _provider.State = "past_due";
        var account = await _client.GetFromJsonAsync<SubscriptionsResponse>("/api/my-subscriptions");
        Assert.AreEqual("past_due", account!.Subscriptions.Single().State);
        await SignInAsync("admin@microsoft.com");
        var other = await _client.GetFromJsonAsync<SubscriptionsResponse>("/api/my-subscriptions");
        Assert.AreEqual(0, other!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task RefreshesActiveEnrollmentWhenCreateOmitsDates()
    {
        await SignInAsync();
        _provider.DelayBillingDate = true;
        var response = await SubscribeAsync();
        var summary = await response.Content.ReadFromJsonAsync<SubscriptionDto>();
        Assert.AreEqual(DateTimeOffset.Parse("2030-01-01T00:00:00Z"), summary!.NextBillingDate);
        Assert.AreEqual(1, _provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task OverlappingRequestsCannotBothWrite()
    {
        await SignInAsync();
        _provider.HoldWrites = true;
        var first = SubscribeAsync();
        await _provider.CustomerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(HttpStatusCode.Conflict, (await SubscribeAsync()).StatusCode);
        _provider.AllowCustomer.SetResult();
        await _provider.SubscriptionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(HttpStatusCode.Conflict, (await SubscribeAsync()).StatusCode);
        _provider.AllowSubscription.SetResult();
        Assert.AreEqual(HttpStatusCode.OK, (await first).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _provider.CustomerWrites);
        Assert.AreEqual(1, _provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task RefusedWriteReleasesClaimAndDoesNotLeakErrorText()
    {
        await SignInAsync();
        _provider.Reject = true;
        var refused = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.IsFalse((await refused.Content.ReadAsStringAsync()).Contains("private detail"));
        _provider.Reject = false;
        Assert.AreEqual(HttpStatusCode.OK, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _provider.CustomerWrites);
        Assert.AreEqual(2, _provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task UncertainWriteBlocksReplay()
    {
        await SignInAsync();
        _provider.Unavailable = true;
        Assert.AreEqual(HttpStatusCode.Conflict, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task MalformedCatalogFailsClosed()
    {
        await SignInAsync();
        _provider.Malformed = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(0, _provider.CustomerWrites);
    }

    private sealed class BillingStub : HttpMessageHandler
    {
        public int Calls, CustomerWrites, SubscriptionWrites, FullPages;
        public bool HoldWrites, DropAfterCommit, Reject, Unavailable, Malformed, DelayBillingDate;
        public string State = "active";
        public readonly TaskCompletionSource CustomerStarted = new(), SubscriptionStarted = new();
        public readonly TaskCompletionSource AllowCustomer = new(), AllowSubscription = new();
        private string? _customer, _subscription;

        private static object Product(string handle = "silver", string family = "offered",
            bool archived = false, bool card = false) => new
        {
            handle, name = "Silver", price_in_cents = 7500, interval = 1, interval_unit = "month",
            product_family = new { handle = family }, require_credit_card = card,
            archived_at = archived ? "2025-01-01T00:00:00Z" : null
        };

        private object Customer => new { id = 31, reference = _customer };
        private object Subscription(bool creating = false) => new
        {
            subscription = new
            {
                id = 73, reference = _subscription, customer = Customer, product = Product(),
                state = State, product_price_in_cents = 6900, currency = "EUR",
                next_assessment_at = DelayBillingDate && creating ? null : "2030-01-01T00:00:00Z"
            }
        };

        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(value) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            var uri = request.RequestUri!;
            Assert.AreEqual("example.invalid", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            switch (request.Method.Method, uri.AbsolutePath)
            {
                case ("GET", "/billing/products.json"):
                    if (FullPages > 0)
                    {
                        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query);
                        Assert.AreEqual("200", query["per_page"].ToString());
                        if (int.Parse(query["page"].ToString()) <= FullPages)
                            return Json(Enumerable.Repeat(new { product = Product("foreign", "other") }, 200));
                    }
                    if (Malformed) return Json(new[] { new { unexpected = true } });
                    return Json(new[]
                    {
                        new { product = Product() }, new { product = Product("foreign", "other") },
                        new { product = Product("retired", archived: true) }, new { product = Product("card", card: true) }
                    });
                case ("GET", "/billing/customers/lookup.json"):
                    return _customer != null && uri.Query.Contains("reference=" + _customer)
                        ? Json(new { customer = Customer }) : Json(new { }, HttpStatusCode.NotFound);
                case ("POST", "/billing/customers.json"):
                    Interlocked.Increment(ref CustomerWrites);
                    if (HoldWrites)
                    {
                        CustomerStarted.TrySetResult();
                        await AllowCustomer.Task.WaitAsync(ct);
                    }
                    var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                    var customer = body.GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    _customer = customer.GetProperty("reference").GetString();
                    if (DropAfterCommit) throw new HttpRequestException();
                    return Json(new { customer = Customer });
                case ("GET", "/billing/customers/31/subscriptions.json"):
                    return Json(_subscription == null ? Array.Empty<object>() : new[] { Subscription() });
                case ("POST", "/billing/subscriptions.json"):
                    Interlocked.Increment(ref SubscriptionWrites);
                    if (HoldWrites)
                    {
                        SubscriptionStarted.TrySetResult();
                        await AllowSubscription.Task.WaitAsync(ct);
                    }
                    if (Reject) return Json(new { errors = new[] { "private detail" } }, HttpStatusCode.UnprocessableEntity);
                    if (Unavailable) return Json(new { }, HttpStatusCode.ServiceUnavailable);
                    var enrollment = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("subscription");
                    Assert.AreEqual(31, enrollment.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("silver", enrollment.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", enrollment.GetProperty("payment_collection_method").GetString());
                    _subscription = enrollment.GetProperty("reference").GetString();
                    if (DropAfterCommit) throw new HttpRequestException();
                    return Json(Subscription(creating: true));
                default:
                    throw new InvalidOperationException("Unexpected billing request.");
            }
        }
    }
}
