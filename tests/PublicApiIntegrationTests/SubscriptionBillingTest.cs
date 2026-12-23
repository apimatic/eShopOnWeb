using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionBillingTest
{
    [TestMethod]
    public async Task RecoversBothWritesWhenTheConnectionDropsAfterMaxioCommits()
    {
        using var provider = new BillingHandler { DropWriteResponses = true };
        using var http = new HttpClient(provider);
        var database = NewDatabase();
        await using var firstDb = new AppIdentityDbContext(database);
        var first = CreateBilling(http, firstDb);
        var user = new ApplicationUser { Email = "shopper@example.test" };

        var (subscription, created) = await first.SubscribeAsync(user, "test-plan", CancellationToken.None);
        Assert.IsFalse(created);
        Assert.AreEqual(42, subscription.Id);
        Assert.AreEqual(1, provider.CustomerWrites);
        Assert.AreEqual(1, provider.SubscriptionWrites);
        CollectionAssert.AreEquivalent(new int?[] { 12, 42 },
            await firstDb.BillingWriteClaims.Select(claim => claim.ProviderId).ToArrayAsync());

        await using var secondDb = new AppIdentityDbContext(database);
        var second = CreateBilling(http, secondDb);
        var (replayed, replayCreated) = await second.SubscribeAsync(user, "test-plan", CancellationToken.None);
        Assert.AreEqual(subscription, replayed);
        Assert.IsFalse(replayCreated);
        Assert.AreEqual(1, provider.CustomerWrites);
        Assert.AreEqual(1, provider.SubscriptionWrites);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ConcurrentRequestCannotSendTheSameWriteTwice(bool pauseCustomerWrite)
    {
        using var provider = new BillingHandler { PauseCustomerWrite = pauseCustomerWrite, PauseSubscriptionWrite = !pauseCustomerWrite };
        using var http = new HttpClient(provider);
        var database = NewDatabase();
        await using var firstDb = new AppIdentityDbContext(database);
        await using var secondDb = new AppIdentityDbContext(database);
        var first = CreateBilling(http, firstDb);
        var second = CreateBilling(http, secondDb);
        var user = new ApplicationUser { Email = "shopper@example.test" };

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var enrollment = first.SubscribeAsync(user, "test-plan", deadline.Token);
        try
        {
            await provider.WriteStarted.Task.WaitAsync(deadline.Token);
            var inProgress = await Assert.ThrowsExceptionAsync<BillingException>(
                () => second.SubscribeAsync(user, "test-plan", deadline.Token));
            Assert.AreEqual(409, inProgress.StatusCode);
        }
        finally
        {
            provider.ContinueWrite.TrySetResult();
        }

        var (subscription, created) = await enrollment;
        Assert.IsTrue(created);
        Assert.AreEqual(42, subscription.Id);
        Assert.AreEqual(1, provider.CustomerWrites);
        Assert.AreEqual(1, provider.SubscriptionWrites);
    }

    private static DbContextOptions<AppIdentityDbContext> NewDatabase() =>
        new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

    private static SubscriptionBilling CreateBilling(HttpClient http, AppIdentityDbContext db)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "fixture", Password = "x" },
            Timeout = TimeSpan.FromSeconds(4)
        };
        options.Server.Production.Us.BaseUrl = "https://billing.example.test/prefix";
        var settings = new MaxioSettings { ProductFamilyHandle = "fixture-family", BaseUrl = options.Server.Production.Us.BaseUrl };
        return new SubscriptionBilling(new MaxioAdvancedBillingClient(http, options), settings, db,
            NullLogger<SubscriptionBilling>.Instance);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        private string? _customerReference;
        private string? _subscriptionReference;
        private int _customerWrites;
        private int _subscriptionWrites;

        public bool DropWriteResponses { get; init; }
        public bool PauseCustomerWrite { get; init; }
        public bool PauseSubscriptionWrite { get; init; }
        public int CustomerWrites => _customerWrites;
        public int SubscriptionWrites => _subscriptionWrites;
        public TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ContinueWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.example.test", uri.Host);
            var path = Uri.UnescapeDataString(uri.AbsolutePath);
            switch (path)
            {
                case "/prefix/product_families/handle:fixture-family/products.json":
                    return Json(new[] { new { product = new
                    {
                        handle = "test-plan", name = "Test", price_in_cents = 990, interval = 1,
                        interval_unit = "month", require_credit_card = false
                    } } });
                case "/prefix/customers.json":
                    Interlocked.Increment(ref _customerWrites);
                    await WaitIfPausedAsync(PauseCustomerWrite, ct);
                    _customerReference = await ReadReferenceAsync(request, "customer", ct);
                    return FinishWrite(Customer());
                case "/prefix/customers/lookup.json":
                    return Lookup(uri, _customerReference, Customer);
                case "/prefix/subscriptions.json":
                    Interlocked.Increment(ref _subscriptionWrites);
                    await WaitIfPausedAsync(PauseSubscriptionWrite, ct);
                    _subscriptionReference = await ReadReferenceAsync(request, "subscription", ct);
                    return FinishWrite(Subscription());
                case "/prefix/subscriptions/lookup.json":
                    return Lookup(uri, _subscriptionReference, Subscription);
                default:
                    throw new InvalidOperationException($"Unexpected billing fixture path {path}");
            }
        }

        private async Task WaitIfPausedAsync(bool pause, CancellationToken cancellationToken)
        {
            if (pause)
            {
                WriteStarted.TrySetResult();
                await ContinueWrite.Task.WaitAsync(cancellationToken);
            }
        }

        private HttpResponseMessage FinishWrite(object response) => DropWriteResponses
            ? throw new HttpRequestException("Simulated lost response after commit.")
            : Json(response);

        private static async Task<string> ReadReferenceAsync(
            HttpRequestMessage request, string resource, CancellationToken ct)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            return body.RootElement.GetProperty(resource).GetProperty("reference").GetString()!;
        }

        private static HttpResponseMessage Lookup(Uri uri, string? reference, Func<object> result) =>
            reference is not null && uri.Query == $"?reference={Uri.EscapeDataString(reference)}"
                ? Json(result())
                : new HttpResponseMessage(HttpStatusCode.NotFound);

        private object Customer() => new { customer = new { id = 12, reference = _customerReference } };

        private object Subscription() => new
        {
            subscription = new
            {
                id = 42, reference = _subscriptionReference, state = "active", product_price_in_cents = 990,
                customer = new { id = 12 }, product = new { handle = "test-plan", name = "Test" }, currency = "USD"
            }
        };

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
