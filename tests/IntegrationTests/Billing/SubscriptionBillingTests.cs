using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Billing;

public class SubscriptionBillingTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CommittedWriteWithLostResponseIsReconciledWithoutResending(bool loseCustomer, bool loseSubscription)
    {
        using var maxio = new Provider { LoseCustomer = loseCustomer, LoseSubscription = loseSubscription };
        var db = Options();
        var result = await SubscribeAsync(maxio, db);
        Assert.NotNull(result.Subscription);
        Assert.Equal(71, result.Subscription.Id);
        Assert.Equal(29900, result.Subscription.PriceInCents);
        Assert.Equal("active", result.Subscription.State);
        Assert.NotNull(result.Subscription.NextBillingAt);
        Assert.Equal(71, (await SubscribeAsync(maxio, db)).Subscription?.Id);
        Assert.Equal(1, maxio.CustomerPosts);
        Assert.Equal(1, maxio.SubscriptionPosts);
    }

    [Fact]
    public async Task InFlightAndUnobservableSubscriptionNeverSendsSecondPostAndWorkerSettlesIt()
    {
        using var maxio = new Provider { LoseSubscription = true, HideSubscription = true, PauseSubscription = true };
        var db = Options();
        var first = SubscribeAsync(maxio, db);
        await maxio.SubscriptionEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var second = await SubscribeAsync(maxio, db);
            Assert.Null(second.Subscription);
            Assert.Equal(1, maxio.SubscriptionPosts);
        }
        finally { maxio.SubscriptionMayReturn.SetResult(); }
        Assert.Null((await first).Subscription);
        Assert.Null((await SubscribeAsync(maxio, db)).Subscription);
        Assert.Equal(1, maxio.SubscriptionPosts);
        Assert.Equal(1, maxio.CustomerPosts);

        await using var ctx = new CatalogContext(db);
        var claim = await ctx.Set<BillingClaim>().SingleAsync(x => x.Reference.StartsWith("eshop-s-"));
        Assert.Null(claim.ProviderId);
        claim.NextCheckAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        await ctx.SaveChangesAsync();
        maxio.HideSubscription = false;
        await Billing(maxio, ctx).ReconcileAsync(true, default);
        Assert.Equal(71, claim.ProviderId);
        Assert.Equal(1, maxio.SubscriptionPosts);
    }

    [Fact]
    public async Task WorkerContinuesSignupAfterTheCustomerBecomesVisible()
    {
        using var maxio = new Provider { LoseCustomer = true, HideCustomer = true };
        var db = Options();
        Assert.Null((await SubscribeAsync(maxio, db)).Subscription);
        Assert.Equal(1, maxio.CustomerPosts);
        Assert.Equal(0, maxio.SubscriptionPosts);
        await using var ctx = new CatalogContext(db);
        var billing = Billing(maxio, ctx);
        Assert.Equal(new[] { "pro" }, (await billing.GetAccountAsync("shopper", true, default)).PendingPlanHandles);
        foreach (var claim in ctx.Set<BillingClaim>()) claim.NextCheckAt = DateTimeOffset.UtcNow.AddSeconds(-1);
        await ctx.SaveChangesAsync();
        maxio.HideCustomer = false;
        await billing.ReconcileAsync(true, default);
        Assert.Equal(1, maxio.CustomerPosts);
        Assert.Equal(1, maxio.SubscriptionPosts);
        Assert.Equal(71, (await SubscribeAsync(maxio, db)).Subscription?.Id);
    }

    [Fact]
    public async Task InFlightCustomerClaimStopsConcurrentCustomerPost()
    {
        using var maxio = new Provider { PauseCustomer = true };
        var db = Options();
        var first = SubscribeAsync(maxio, db);
        await maxio.CustomerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            Assert.Null((await SubscribeAsync(maxio, db)).Subscription);
            Assert.Equal(1, maxio.CustomerPosts);
        }
        finally { maxio.CustomerMayReturn.SetResult(); }
        Assert.NotNull((await first).Subscription);
        Assert.Equal(1, maxio.SubscriptionPosts);
    }

    [Fact]
    public async Task UnofferedPlanAndNonSandboxSiteCannotWrite()
    {
        using var maxio = new Provider();
        await using var ctx = new CatalogContext(Options());
        var billing = Billing(maxio, ctx);
        var invalid = await Assert.ThrowsAsync<BillingException>(() => billing.SubscribeAsync("shopper", "test@example.invalid", "not-offered", true, default));
        Assert.Equal("plan_not_offered", invalid.Code);
        maxio.Sandbox = false;
        await Assert.ThrowsAsync<BillingException>(() => billing.SubscribeAsync("shopper", "test@example.invalid", "pro", true, default));
        Assert.Equal(0, maxio.CustomerPosts + maxio.SubscriptionPosts);
    }

    private static readonly MaxioSettings Settings = new() { Subdomain = "fixture", ProductFamilyHandle = "family" };
    private static DbContextOptions<CatalogContext> Options() => new DbContextOptionsBuilder<CatalogContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
    private static SubscriptionBilling Billing(Provider provider, CatalogContext db) =>
        new(new MaxioGateway(provider.Client, Settings, NullLogger<MaxioGateway>.Instance),
            new BillingClaimStore(db), Settings, NullLogger<SubscriptionBilling>.Instance);
    private static async Task<SignupResult> SubscribeAsync(Provider provider, DbContextOptions<CatalogContext> db)
    {
        await using var ctx = new CatalogContext(db);
        return await Billing(provider, ctx).SubscribeAsync("shopper", "test@example.invalid", "pro", true, default);
    }

    private sealed class Provider : HttpMessageHandler
    {
        private readonly HttpClient _http;
        private string _customerReference;
        private string _subscriptionReference;
        public readonly MaxioAdvancedBillingClient Client;
        public int CustomerPosts, SubscriptionPosts;
        public bool LoseCustomer, LoseSubscription, HideSubscription, HideCustomer, PauseCustomer, PauseSubscription;
        public bool Sandbox = true;
        public readonly TaskCompletionSource CustomerEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource CustomerMayReturn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource SubscriptionEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource SubscriptionMayReturn = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Provider()
        {
            _http = new HttpClient(this, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
            var options = new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = "fake", Password = "x" },
                Retry = RetryOptions.Disabled(), Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
            };
            options.Server.Production.Us.BaseUrl = "https://fake.invalid/proxy";
            Client = new(_http, options);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = Uri.UnescapeDataString(request.RequestUri.AbsolutePath);
            Assert.StartsWith("/proxy/", path);
            path = path.Substring("/proxy".Length);
            if (path == "/site.json") return Json(new { site = new { subdomain = "fixture", currency = "USD", test = Sandbox, relationship_invoicing_enabled = true } });
            if (path == "/product_families/handle:family/products.json")
                return Json(new[] { new { product = new { id = 41, name = "Pro", handle = "pro", price_in_cents = 29900, interval = 1, interval_unit = "month", require_credit_card = false } } });
            if (path == "/customers/lookup.json")
                return _customerReference == null || HideCustomer ? Missing() : Json(new { customer = Customer() });
            if (path == "/subscriptions/lookup.json")
                return _subscriptionReference == null || HideSubscription ? Missing() : Subscription();
            if (path == "/customers.json" && request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref CustomerPosts);
                if (PauseCustomer)
                {
                    CustomerEntered.TrySetResult();
                    await CustomerMayReturn.Task.WaitAsync(ct);
                }
                using var body = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct));
                _customerReference = body.RootElement.GetProperty("customer").GetProperty("reference").GetString();
                if (LoseCustomer) throw new HttpRequestException("Simulate a lost response after commit.");
                return Json(new { customer = Customer() });
            }
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref SubscriptionPosts);
                if (PauseSubscription)
                {
                    SubscriptionEntered.TrySetResult();
                    await SubscriptionMayReturn.Task.WaitAsync(ct);
                }
                using var body = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct));
                var signup = body.RootElement.GetProperty("subscription");
                Assert.Equal(13, signup.GetProperty("customer_id").GetInt32());
                Assert.Equal("pro", signup.GetProperty("product_handle").GetString());
                Assert.Equal("remittance", signup.GetProperty("payment_collection_method").GetString());
                _subscriptionReference = signup.GetProperty("reference").GetString();
                if (LoseSubscription) throw new HttpRequestException("Simulate a lost response after commit.");
                return Subscription();
            }
            throw new InvalidOperationException($"Unexpected test call {request.Method} {path}.");
        }

        private static HttpResponseMessage Missing() => new(HttpStatusCode.NotFound) { Content = new StringContent("") };
        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK)
        { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
        private object Customer() => new { id = 13, reference = _customerReference };
        private HttpResponseMessage Subscription() => Json(new { subscription = new { id = 71,
            reference = _subscriptionReference, customer = Customer(), product = new { handle = "pro", name = "Pro" },
            product_price_in_cents = 29900, currency = "USD", state = "active", current_period_ends_at = "2030-02-15T00:00:00Z" } });
        protected override void Dispose(bool disposing)
        {
            if (disposing) _http.Dispose();
            base.Dispose(disposing);
        }
    }
}
