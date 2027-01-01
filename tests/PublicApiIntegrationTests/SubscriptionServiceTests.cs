using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionServiceTests
{
    [TestMethod]
    public async Task ConcurrentEnrollmentCreatesOnlyOneSubscription()
    {
        var api = new FakeBillingApi();
        await using var db = Database();
        var service = Service(api, db);
        var user = new ApplicationUser { Id = "account-1", Email = "shopper@example.test" };
        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => service.Subscribe(user, "plan-a", CancellationToken.None)));
        Assert.IsTrue(responses.All(x => x.Id == 42 && x.PriceInCents == 2900));
        Assert.AreEqual(1, api.CustomerCreates);
        Assert.AreEqual(1, api.SubscriptionCreates);
        Assert.AreEqual("remittance", api.CollectionMethod);
        Assert.IsFalse(string.IsNullOrWhiteSpace(api.UniquenessToken));
    }

    [TestMethod]
    public async Task UncertainEnrollmentIsNotSubmittedAgain()
    {
        var api = new FakeBillingApi { FailSubmission = true };
        await using var db = Database();
        var service = Service(api, db);
        var user = new ApplicationUser { Id = "account-2", Email = "shopper@example.test" };
        await Assert.ThrowsExceptionAsync<EnrollmentPendingException>(() => service.Subscribe(user, "plan-a", CancellationToken.None));
        await Assert.ThrowsExceptionAsync<EnrollmentPendingException>(() => service.Subscribe(user, "plan-a", CancellationToken.None));
        Assert.AreEqual(1, api.SubscriptionCreates);
    }

    [TestMethod]
    public async Task RejectedEnrollmentCanBeRetried()
    {
        var api = new FakeBillingApi { RejectSubmission = true };
        await using var db = Database();
        var service = Service(api, db);
        var user = new ApplicationUser { Id = "account-3", Email = "shopper@example.test" };
        var error = await Assert.ThrowsExceptionAsync<MaxioException>(() => service.Subscribe(user, "plan-a", CancellationToken.None));
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, error.Status);
        api.RejectSubmission = false;
        var result = await service.Subscribe(user, "plan-a", CancellationToken.None);
        Assert.AreEqual(42L, result.Id);
        Assert.AreEqual(2, api.SubscriptionCreates);
    }

    [TestMethod]
    public void SqlServerMigrationIncludesTheReservationKey()
    {
        using var db = new AppIdentityDbContext(new DbContextOptionsBuilder<AppIdentityDbContext>().UseSqlServer("Server=unused;Database=unused;Integrated Security=true;TrustServerCertificate=true").Options);
        var sql = db.GetService<IMigrator>().GenerateScript();
        StringAssert.Contains(sql, "CREATE TABLE [SubscriptionEnrollments]");
        StringAssert.Contains(sql, "PRIMARY KEY ([Site], [UserId], [ProductHandle])");
    }

    private static AppIdentityDbContext Database() => new(new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static SubscriptionService Service(FakeBillingApi api, AppIdentityDbContext db)
    {
        var options = Options.Create(new MaxioSettings { ApiKey = "test-key", BaseUrl = "https://billing.example.test/custom-prefix", ProductFamilyHandle = "family" });
        return new SubscriptionService(new MaxioTransport(options, api), db, new EnrollmentGate());
    }

    private sealed class FakeBillingApi : HttpMessageHandler
    {
        public int CustomerCreates { get; private set; }
        public int SubscriptionCreates { get; private set; }
        public bool FailSubmission { get; set; }
        public bool RejectSubmission { get; set; }
        public string? CollectionMethod { get; private set; }
        public string? UniquenessToken { get; private set; }
        private string? _customerReference;
        private long? _subscriptionId;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.IsTrue(request.RequestUri!.AbsolutePath.StartsWith("/custom-prefix/"));
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            var path = request.RequestUri.AbsolutePath.Substring("/custom-prefix/".Length);
            if (path == "site.json") return Json("{\"site\":{\"currency\":\"USD\",\"relationship_invoicing_enabled\":true}}");
            if (path.EndsWith("/products.json")) return Json(request.RequestUri.Query.Contains("page=1") ? "[{\"product\":{\"name\":\"Plan A\",\"handle\":\"plan-a\",\"price_in_cents\":2900,\"interval\":1,\"interval_unit\":\"month\"}}]" : "[]");
            if (path == "customers/lookup.json") return _customerReference == null ? NotFound() : Customer();
            if (path == "customers.json" && request.Method == HttpMethod.Post)
            {
                CustomerCreates++;
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                _customerReference = body.RootElement.GetProperty("customer").GetProperty("reference").GetString();
                return Customer();
            }
            if (path == "subscriptions.json" && request.Method == HttpMethod.Post)
            {
                SubscriptionCreates++;
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var root = body.RootElement;
                CollectionMethod = root.GetProperty("subscription").GetProperty("payment_collection_method").GetString();
                UniquenessToken = root.GetProperty("uniqueness_token").GetString();
                if (FailSubmission) return new HttpResponseMessage(HttpStatusCode.InternalServerError);
                if (RejectSubmission) return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity);
                _subscriptionId = 42;
                return Subscription();
            }
            if (path == "subscriptions/lookup.json") return _subscriptionId == null ? NotFound() : Subscription();
            if (path == "subscriptions/42.json") return Subscription();
            return NotFound();
        }

        private HttpResponseMessage Customer() => Json($"{{\"customer\":{{\"id\":7,\"reference\":\"{_customerReference}\"}}}}");
        private HttpResponseMessage Subscription() => Json($"{{\"subscription\":{{\"id\":42,\"state\":\"active\",\"product_price_in_cents\":2900,\"payment_collection_method\":\"remittance\",\"customer\":{{\"reference\":\"{_customerReference}\"}},\"product\":{{\"handle\":\"plan-a\",\"name\":\"Plan A\",\"interval\":1,\"interval_unit\":\"month\"}}}}}}");
        private static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound);
        private static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK) { Content = new StringContent(value, Encoding.UTF8, "application/json") };
    }
}
