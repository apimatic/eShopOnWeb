using System;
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
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionBillingTests
{
    [TestMethod]
    public async Task ConcurrentRequestsClaimBeforeCreatingAndReplayReturnsSameSubscription()
    {
        var handler = new BillingStub { HoldCustomer = true };
        var options = new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        using var db1 = new CatalogContext(options);
        using var db2 = new CatalogContext(options);
        using var db3 = new CatalogContext(options);
        var client = Client(handler);
        var user = new ApplicationUser { Id = "user-1", Email = "shopper@example.test" };
        var first = Service(client, db1).Subscribe(user, "plan", CancellationToken.None);
        await handler.CustomerStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await Assert.ThrowsExceptionAsync<BillingPendingException>(() => Service(client, db2).Subscribe(user, "plan", CancellationToken.None));
        }
        finally { handler.ContinueCustomer.TrySetResult(); }
        var created = await first;
        var replay = await Service(client, db3).Subscribe(user, "plan", CancellationToken.None);
        Assert.AreEqual(created.Id, replay.Id);
        Assert.AreEqual(1, handler.CustomerPosts);
        Assert.AreEqual(1, handler.SubscriptionPosts);
    }

    [TestMethod]
    public async Task LostCreateResponsesAreReconciledWithoutAnotherWrite()
    {
        var handler = new BillingStub { LoseResponses = true };
        var options = new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        using var db = new CatalogContext(options);
        var result = await Service(Client(handler), db).Subscribe(new ApplicationUser { Id = "user-2", Email = "shopper@example.test" }, "plan", CancellationToken.None);
        Assert.AreEqual(22, result.Id);
        Assert.AreEqual(1, handler.CustomerPosts);
        Assert.AreEqual(1, handler.SubscriptionPosts);
    }

    [TestMethod]
    public async Task UnresolvedCustomerCreationRemainsClaimed()
    {
        var handler = new BillingStub { LoseResponses = true, HideCustomer = true };
        var options = new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        using var db1 = new CatalogContext(options);
        using var db2 = new CatalogContext(options);
        var client = Client(handler);
        var user = new ApplicationUser { Id = "user-3", Email = "shopper@example.test" };
        await Assert.ThrowsExceptionAsync<BillingPendingException>(() => Service(client, db1).Subscribe(user, "plan", CancellationToken.None));
        await Assert.ThrowsExceptionAsync<BillingPendingException>(() => Service(client, db2).Subscribe(user, "plan", CancellationToken.None));
        Assert.AreEqual(1, handler.CustomerPosts);
        Assert.AreEqual(0, handler.SubscriptionPosts);
    }

    private static SubscriptionBillingService Service(MaxioAdvancedBillingClient client, CatalogContext db) =>
        new(client, new BillingSettings { ProductFamilyHandle = "family" }, db, NullLogger<SubscriptionBillingService>.Instance);

    private static MaxioAdvancedBillingClient Client(HttpMessageHandler handler)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
            Retry = RetryOptions.Disabled(),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        options.Server.Production.Us.BaseUrl = "https://billing.example.test";
        return new MaxioAdvancedBillingClient(new HttpClient(handler), options);
    }

    private sealed class BillingStub : HttpMessageHandler
    {
        public bool HoldCustomer { get; init; }
        public bool LoseResponses { get; init; }
        public bool HideCustomer { get; init; }
        public int CustomerPosts;
        public int SubscriptionPosts;
        public TaskCompletionSource CustomerStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ContinueCustomer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string? _customerReference;
        private string? _subscriptionReference;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("product_families")) return Json("[{\"product\":{\"handle\":\"plan\",\"name\":\"Plan\",\"price_in_cents\":2900}}]");
            if (request.Method == HttpMethod.Post && path == "/customers.json")
            {
                Interlocked.Increment(ref CustomerPosts);
                var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var reference = body.RootElement.GetProperty("customer").GetProperty("reference").GetString();
                CustomerStarted.TrySetResult();
                if (HoldCustomer) await ContinueCustomer.Task.WaitAsync(cancellationToken);
                _customerReference = reference;
                if (LoseResponses) throw new HttpRequestException("Response lost");
                return Customer();
            }
            if (path == "/customers/lookup.json") return _customerReference == null || HideCustomer ? NotFound() : Customer();
            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                Interlocked.Increment(ref SubscriptionPosts);
                var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                _subscriptionReference = body.RootElement.GetProperty("subscription").GetProperty("reference").GetString();
                if (LoseResponses) throw new HttpRequestException("Response lost");
                return Subscription();
            }
            if (path == "/subscriptions/lookup.json") return _subscriptionReference == null ? NotFound() : Subscription();
            return NotFound();
        }
        private HttpResponseMessage Customer() => Json(JsonSerializer.Serialize(new { customer = new { id = 11, reference = _customerReference } }));
        private HttpResponseMessage Subscription() => Json(JsonSerializer.Serialize(new { subscription = new { id = 22, reference = _subscriptionReference, state = "active", product_price_in_cents = 2900, product = new { handle = "plan", name = "Plan" } } }));
        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        private static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound) { Content = new StringContent("") };
    }
}
