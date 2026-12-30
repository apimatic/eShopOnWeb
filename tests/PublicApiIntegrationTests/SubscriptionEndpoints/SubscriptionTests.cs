using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private const string Plans = "/api/subscription-plans";
    private const string Mine = "/api/my-subscriptions";
    private const string Subscribe = "/api/subscriptions";
    private readonly BillingStub _billing = new();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public async Task SetUp()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureServices(services =>
            {
                var database = Guid.NewGuid().ToString();
                services.AddScoped(_ => new DbContextOptionsBuilder<AppIdentityDbContext>()
                    .UseInMemoryDatabase(database).Options);
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => _billing);
            });
        });
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await SignInAsync("demouser@microsoft.com");
    }

    [TestCleanup]
    public void CleanUp()
    {
        _client?.Dispose();
        _factory?.Dispose();
    }

    private async Task SignInAsync(string username)
    {
        var response = await _client.PostAsJsonAsync("/api/authenticate",
            new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var auth = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.Token);
    }

    private Task<HttpResponseMessage> EnrollAsync(string planHandle = "monthly") =>
        _client.PostAsJsonAsync(Subscribe, new { planHandle });

    [TestMethod]
    public async Task CookieAloneCannotAccessBilling()
    {
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await EnrollAsync()).StatusCode);
        Assert.AreEqual(0, _billing.Requests);
    }

    [TestMethod]
    public async Task OnlyListedPlansCanBePurchased()
    {
        var catalog = await _client.GetFromJsonAsync<SubscriptionPlansResponse>(Plans);
        Assert.AreEqual("monthly", catalog!.Plans.Single().Handle);
        Assert.IsFalse(catalog.IsTruncated);
        foreach (var handle in new[] { "archived", "foreign", "card", "unknown", " " })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await EnrollAsync(handle)).StatusCode);
        var spoof = await _client.PostAsJsonAsync(Subscribe, new { planHandle = "monthly", customerId = 100 });
        Assert.AreEqual(HttpStatusCode.BadRequest, spoof.StatusCode);
        Assert.AreEqual(0, _billing.CustomerWrites);
        Assert.AreEqual(0, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ReplayAndAccountUseCurrentProviderDataEvenWithoutLocalClaims()
    {
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<MySubscriptionsResponse>(Mine))!.Subscriptions.Count);
        var result = await (await EnrollAsync()).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<SubscriptionDetails>();
        Assert.AreEqual(1234L, result!.Plan.PriceInCents);
        Assert.AreEqual("active", result.State);
        Assert.AreEqual("month", result.Plan.IntervalUnit);
        Assert.AreEqual(DateTimeOffset.Parse("2030-02-04T00:00:00Z"), result.NextBillingDate);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        Assert.AreEqual(2, db.BillingClaims.Count(c => c.ProviderId != null));
        db.BillingClaims.RemoveRange(db.BillingClaims);
        await db.SaveChangesAsync();

        _billing.State = "paused";
        var mine = (await _client.GetFromJsonAsync<MySubscriptionsResponse>(Mine))!.Subscriptions.Single();
        Assert.AreEqual(result.Id, mine.Id);
        Assert.AreEqual("paused", mine.State);
        var replay = await (await EnrollAsync()).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<SubscriptionDetails>();
        Assert.AreEqual(mine, replay);
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);

        await SignInAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<MySubscriptionsResponse>(Mine))!.Subscriptions.Count);
    }

    [TestMethod]
    [DataRow("customer")]
    [DataRow("subscription")]
    public async Task LostResponseIsReconciledWithoutResending(string resource)
    {
        _billing.LoseResponse = resource;
        var result = await (await EnrollAsync()).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<SubscriptionDetails>();
        Assert.AreEqual(73, result!.Id);
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    [TestMethod]
    [DataRow("customer")]
    [DataRow("subscription")]
    public async Task SimultaneousRequestsCannotBothWrite(string resource)
    {
        _billing.Block = resource;
        var first = EnrollAsync();
        try
        {
            await _billing.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(HttpStatusCode.Conflict, (await EnrollAsync()).StatusCode);
        }
        finally
        {
            _billing.Release.TrySetResult();
        }
        (await first).EnsureSuccessStatusCode();
        (await EnrollAsync()).EnsureSuccessStatusCode();
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task RejectionReleasesClaimAndDoesNotExposeProviderDetails()
    {
        _billing.Reject = true;
        var rejected = await EnrollAsync();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.IsFalse((await rejected.Content.ReadAsStringAsync()).Contains("private detail"));
        _billing.Reject = false;
        (await EnrollAsync()).EnsureSuccessStatusCode();
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(2, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task UnconfirmedWriteRemainsBlockedUntilVisible()
    {
        _billing.LoseResponse = "subscription";
        _billing.HideSubscription = true;
        Assert.AreEqual(HttpStatusCode.Conflict, (await EnrollAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await EnrollAsync()).StatusCode);
        _billing.HideSubscription = false;
        (await EnrollAsync()).EnsureSuccessStatusCode();
        Assert.AreEqual(1, _billing.SubscriptionWrites);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        Assert.AreEqual(2, db.BillingClaims.Count(c => c.ProviderId != null));
    }

    [TestMethod]
    public async Task TransientReadIsRetried()
    {
        _billing.FailFirstRead = true;
        (await _client.GetAsync(Plans)).EnsureSuccessStatusCode();
        Assert.AreEqual(2, _billing.Requests);
    }

    [TestMethod]
    public async Task CatalogCapIsVisibleAndCannotAuthorizeAnUnlistedPlan()
    {
        _billing.FullPages = true;
        var result = await _client.GetFromJsonAsync<SubscriptionPlansResponse>(Plans);
        Assert.IsTrue(result!.IsTruncated);
        Assert.AreEqual(25, _billing.Requests);
        Assert.AreEqual(HttpStatusCode.BadGateway, (await EnrollAsync("unlisted")).StatusCode);
        Assert.AreEqual(0, _billing.CustomerWrites);
    }

    [TestMethod]
    public async Task MalformedLookupCannotTriggerACreate()
    {
        _billing.BrokenLookup = true;
        var response = await EnrollAsync();
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("Maxio"));
        Assert.AreEqual(0, _billing.CustomerWrites);
    }

    private sealed class BillingStub : HttpMessageHandler
    {
        public int Requests;
        public int CustomerWrites;
        public int SubscriptionWrites;
        public string? Block;
        public string? LoseResponse;
        public bool Reject;
        public bool HideSubscription;
        public bool FailFirstRead;
        public bool FullPages;
        public bool BrokenLookup;
        public string State = "active";
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string? _reference;
        private string? _subscriptionReference;
        private readonly object _plan = new { handle = "monthly", name = "Monthly", price_in_cents = 1234,
            interval = 1, interval_unit = "month", product_family = new { handle = "sample-family" } };

        private object Customer => new { customer = new { id = 18, reference = _reference } };
        private object Subscription => new { subscription = new { id = 73, state = State, product = _plan,
            customer = new { id = 18 }, currency = "EUR", reference = _subscriptionReference,
            next_assessment_at = "2030-02-04T00:00:00Z" } };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            var path = Uri.UnescapeDataString(uri.AbsolutePath);
            switch (request.Method.Method, path)
            {
                case ("GET", "/gateway/product_families/handle:sample-family/products.json"):
                    if (FailFirstRead && Requests == 1)
                        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    if (FullPages)
                        return Json(Enumerable.Repeat(new { product = _plan }, 200).ToArray());
                    return Json(new object[] { new { product = _plan },
                        new { product = new { handle = "archived", archived_at = "2025-01-01T00:00:00Z" } },
                        new { product = new { handle = "foreign", product_family = new { handle = "elsewhere" } } },
                        new { product = new { handle = "card", require_credit_card = true } } });
                case ("GET", "/gateway/customers/lookup.json"):
                    if (BrokenLookup)
                        return Json(new { });
                    return _reference != null && uri.Query == "?reference=" + _reference
                        ? Json(Customer) : new HttpResponseMessage(HttpStatusCode.NotFound);
                case ("GET", "/gateway/customers/18/subscriptions.json"):
                    return Json(_subscriptionReference == null || HideSubscription
                        ? Array.Empty<object>() : new[] { Subscription });
                case ("POST", "/gateway/customers.json"):
                    Interlocked.Increment(ref CustomerWrites);
                    await WaitIfBlocked("customer", ct);
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    _reference = customer.GetProperty("reference").GetString();
                    if (LoseResponse == "customer")
                        throw new HttpRequestException();
                    return Json(Customer);
                case ("POST", "/gateway/subscriptions.json"):
                    Interlocked.Increment(ref SubscriptionWrites);
                    await WaitIfBlocked("subscription", ct);
                    if (Reject)
                        return Json(new { errors = new[] { "private detail" } }, HttpStatusCode.UnprocessableEntity);
                    var sub = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("subscription");
                    Assert.AreEqual(18, sub.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("monthly", sub.GetProperty("product_handle").GetString());
                    _subscriptionReference = sub.GetProperty("reference").GetString();
                    if (LoseResponse == "subscription")
                        throw new HttpRequestException();
                    return Json(Subscription);
                default:
                    throw new AssertFailedException("Unexpected billing route.");
            }
        }

        private async Task WaitIfBlocked(string resource, CancellationToken ct)
        {
            if (Block == resource)
            {
                Started.TrySetResult();
                await Release.Task.WaitAsync(ct);
            }
        }

        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(value) };
    }
}
