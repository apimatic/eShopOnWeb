using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class EnrollmentTests
{
    private static readonly ApplicationUser User = new() { Id = "user-1", Email = "shopper@example.test" };

    [TestMethod]
    public async Task ConcurrentRequestsCreateOnlyOneSubscription()
    {
        var fake = new BillingHandler { HoldCreate = true };
        var options = Options.Create(new MaxioOptions { ApiKey = Guid.NewGuid().ToString(), BaseUrl = "http://localhost/", ProductFamilyHandle = "family" });
        using var client = new MaxioClient(options, fake);
        var dbOptions = new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db1 = new AppIdentityDbContext(dbOptions);
        await using var db2 = new AppIdentityDbContext(dbOptions);
        var first = new SubscriptionService(client, db1, options).Subscribe(User, "plan", CancellationToken.None);
        await fake.Creating.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.ThrowsExceptionAsync<EnrollmentPendingException>(() => new SubscriptionService(client, db2, options).Subscribe(User, "plan", CancellationToken.None));
        fake.Release.TrySetResult();
        var result = await first;
        var repeat = await new SubscriptionService(client, db2, options).Subscribe(User, "plan", CancellationToken.None);
        Assert.AreEqual(result.Id, repeat.Id);
        Assert.AreEqual(1, fake.Creates);
    }

    [TestMethod]
    public async Task LostResponseIsReconciledWithoutAnotherCreate()
    {
        var fake = new BillingHandler { LoseResponse = true };
        var options = Options.Create(new MaxioOptions { ApiKey = Guid.NewGuid().ToString(), BaseUrl = "http://localhost/", ProductFamilyHandle = "family" });
        using var client = new MaxioClient(options, fake);
        var dbOptions = new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db1 = new AppIdentityDbContext(dbOptions);
        await using var db2 = new AppIdentityDbContext(dbOptions);
        await Assert.ThrowsExceptionAsync<MaxioException>(() => new SubscriptionService(client, db1, options).Subscribe(User, "plan", CancellationToken.None));
        var result = await new SubscriptionService(client, db2, options).Subscribe(User, "plan", CancellationToken.None);
        Assert.AreEqual(42L, result.Id);
        Assert.AreEqual(1, fake.Creates);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public bool HoldCreate { get; init; }
        public bool LoseResponse { get; init; }
        public int Creates;
        public TaskCompletionSource Creating { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _created;
        private const string SubscriptionJson = "{\"subscription\":{\"id\":42,\"state\":\"active\",\"product_price_in_cents\":2900,\"customer\":{\"id\":10},\"product\":{\"handle\":\"plan\",\"name\":\"Plan\"}}}";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("site.json")) return Json("{\"site\":{\"currency\":\"USD\",\"relationship_invoicing_enabled\":true}}");
            if (path.EndsWith("products.json")) return Json("[{\"product\":{\"handle\":\"plan\",\"name\":\"Plan\",\"price_in_cents\":2900,\"interval\":1,\"interval_unit\":\"month\"}}]");
            if (path.EndsWith("customers/lookup.json")) return Json("{\"customer\":{\"id\":10,\"reference\":\"eshop-user-user-1\"}}");
            if (path.EndsWith("subscriptions/lookup.json")) return _created ? Json(SubscriptionJson) : new HttpResponseMessage(HttpStatusCode.NotFound);
            if (path.EndsWith("subscriptions.json") && request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref Creates);
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                Assert.AreEqual("remittance", body.RootElement.GetProperty("subscription").GetProperty("payment_collection_method").GetString());
                Creating.TrySetResult();
                if (HoldCreate) await Release.Task.WaitAsync(ct);
                _created = true;
                if (LoseResponse) throw new HttpRequestException("Simulated lost response");
                return Json(SubscriptionJson);
            }
            throw new InvalidOperationException("Unexpected billing request");
        }

        private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
