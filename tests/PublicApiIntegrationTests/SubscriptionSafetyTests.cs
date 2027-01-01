using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionSafetyTests
{
    [TestMethod]
    public async Task ConcurrentAndRepeatedSignupsUseOneRemoteCreate()
    {
        var handler = new BillingHandler();
        var gate = new EnrollmentGate();
        var dbOptions = Database();
        await using var db1 = new AppIdentityDbContext(dbOptions);
        await using var db2 = new AppIdentityDbContext(dbOptions);
        var first = Service(handler, db1, gate);
        var second = Service(handler, db2, gate);
        var user = new ApplicationUser { Id = "user-1", Email = "user@example.com" };

        var creating = first.Subscribe(user, "plan", CancellationToken.None);
        await handler.Creating.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var pending = await second.Subscribe(user, "plan", CancellationToken.None);
        Assert.IsTrue(pending.Pending);
        Assert.AreEqual(1, handler.CreateCalls);
        handler.Finish.TrySetResult(true);
        var created = await creating;
        var repeated = await second.Subscribe(user, "plan", CancellationToken.None);
        Assert.IsFalse(created.Pending);
        Assert.AreEqual(created.Subscription!.Id, repeated.Subscription!.Id);
        Assert.AreEqual(1, handler.CreateCalls);
    }

    [TestMethod]
    public async Task UnknownOutcomeDoesNotSendAnotherCreate()
    {
        var handler = new BillingHandler { FailCreate = true };
        var gate = new EnrollmentGate();
        var options = Database();
        await using var db1 = new AppIdentityDbContext(options);
        await using var db2 = new AppIdentityDbContext(options);
        var first = Service(handler, db1, gate);
        var retry = Service(handler, db2, gate);
        var user = new ApplicationUser { Id = "user-2", Email = "user@example.com" };

        await Assert.ThrowsExceptionAsync<MaxioException>(() => first.Subscribe(user, "plan", CancellationToken.None));
        var result = await retry.Subscribe(user, "plan", CancellationToken.None);
        Assert.IsTrue(result.Pending);
        Assert.AreEqual(1, handler.CreateCalls);
    }

    [TestMethod]
    public async Task RejectedEnrollmentRequiresReviewBeforeRetry()
    {
        var handler = new BillingHandler { RejectCreate = true };
        var gate = new EnrollmentGate();
        var options = Database();
        await using var db1 = new AppIdentityDbContext(options);
        await using var db2 = new AppIdentityDbContext(options);
        var user = new ApplicationUser { Id = "user-review", Email = "user@example.com" };
        await Assert.ThrowsExceptionAsync<MaxioException>(() => Service(handler, db1, gate).Subscribe(user, "plan", CancellationToken.None));
        await Assert.ThrowsExceptionAsync<EnrollmentReviewException>(() => Service(handler, db2, gate).Subscribe(user, "plan", CancellationToken.None));
        Assert.AreEqual(1, handler.CreateCalls);
    }

    [TestMethod]
    public async Task UnknownPlanDoesNotCreateCustomerOrSubscription()
    {
        var handler = new BillingHandler();
        await using var db = new AppIdentityDbContext(Database());
        var service = Service(handler, db, new EnrollmentGate());
        var user = new ApplicationUser { Id = "user-3", Email = "user@example.com" };
        await Assert.ThrowsExceptionAsync<PlanNotFoundException>(() => service.Subscribe(user, "outside-family", CancellationToken.None));
        Assert.AreEqual(0, handler.CustomerCalls);
        Assert.AreEqual(0, handler.CreateCalls);
    }

    private static DbContextOptions<AppIdentityDbContext> Database() =>
        new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

    private static SubscriptionService Service(BillingHandler handler, AppIdentityDbContext db, EnrollmentGate gate)
    {
        var options = Options.Create(new MaxioOptions { ApiKey = "test", BaseUrl = "http://localhost/prefix/", ProductFamilyHandle = "family" });
        return new SubscriptionService(new MaxioClient(new HttpClient(handler, false), options, new MaxioRequestGate()), db, gate);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public readonly TaskCompletionSource<bool> Creating = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> Finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int CreateCalls;
        public int CustomerCalls;
        public bool FailCreate;
        public bool RejectCreate;
        private bool _created;
        private const string Subscription = "{\"id\":123,\"state\":\"active\",\"product_price_in_cents\":2900,\"current_period_ends_at\":\"2027-02-01T00:00:00Z\",\"payment_collection_method\":\"remittance\",\"customer\":{\"id\":42},\"product\":{\"handle\":\"plan\",\"name\":\"Plan\",\"interval\":1,\"interval_unit\":\"month\",\"product_family\":{\"handle\":\"family\"}}}";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (!path.StartsWith("/prefix/", StringComparison.Ordinal)) throw new InvalidOperationException("Base URL prefix was lost.");
            if (path.EndsWith("/site.json")) return Json("{\"site\":{\"currency\":\"USD\",\"relationship_invoicing_enabled\":true}}");
            if (path.EndsWith("/products.json")) return Json("[{\"product\":{\"handle\":\"plan\",\"name\":\"Plan\",\"price_in_cents\":2900,\"interval\":1,\"interval_unit\":\"month\"}}]");
            if (path.EndsWith("/customers/lookup.json")) { Interlocked.Increment(ref CustomerCalls); return Json("{\"customer\":{\"id\":42}}"); }
            if (path.EndsWith("/subscriptions/lookup.json")) return _created ? Json("{\"subscription\":" + Subscription + "}") : new HttpResponseMessage(HttpStatusCode.NotFound);
            if (path.EndsWith("/subscriptions.json") && request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref CreateCalls);
                if (FailCreate) return new HttpResponseMessage(HttpStatusCode.InternalServerError);
                if (RejectCreate) return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity);
                Creating.TrySetResult(true);
                await Finish.Task.WaitAsync(cancellationToken);
                _created = true;
                return Json("{\"subscription\":" + Subscription + "}");
            }
            throw new InvalidOperationException("Unexpected request: " + path);
        }
        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
