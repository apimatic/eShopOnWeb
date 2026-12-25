using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionEnrollmentTests
{
    [TestMethod]
    public async Task ConcurrentRequestsCreateOnlyOneSubscriptionAndRetryReturnsIt()
    {
        var fake = new FakeMaxio();
        var dbOptions = new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db1 = new AppIdentityDbContext(dbOptions);
        await using var db2 = new AppIdentityDbContext(dbOptions);
        var first = Service(fake, db1).Subscribe(User(), "plan", CancellationToken.None);
        await fake.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.ThrowsExceptionAsync<EnrollmentPendingException>(() => Service(fake, db2).Subscribe(User(), "plan", CancellationToken.None));
        fake.Release.TrySetResult(true);
        var created = await first;
        var repeated = await Service(fake, db2).Subscribe(User(), "plan", CancellationToken.None);
        Assert.AreEqual(created.Id, repeated.Id);
        Assert.AreEqual(1, fake.Creates);
        Assert.AreEqual("remittance", fake.CollectionMethod);
    }

    [TestMethod]
    public async Task UncertainCreateIsNotReplayed()
    {
        var fake = new FakeMaxio { FailCreate = true };
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db1 = new AppIdentityDbContext(options);
        await using var db2 = new AppIdentityDbContext(options);
        var first = Service(fake, db1).Subscribe(User(), "plan", CancellationToken.None);
        await fake.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        fake.Release.TrySetResult(true);
        await Assert.ThrowsExceptionAsync<HttpRequestException>(async () => await first);
        await Assert.ThrowsExceptionAsync<EnrollmentPendingException>(() => Service(fake, db2).Subscribe(User(), "plan", CancellationToken.None));
        Assert.AreEqual(1, fake.Creates);
    }

    private static ApplicationUser User() => new() { Id = "test-user", Email = "shopper@example.test" };
    private static SubscriptionService Service(FakeMaxio fake, AppIdentityDbContext db)
    {
        var options = Options.Create(new MaxioOptions { ApiKey = "test-key", BaseUrl = "https://example.test", ProductFamilyHandle = "family" });
        return new SubscriptionService(new MaxioClient(new HttpClient(fake, false), options), db, options);
    }

    private sealed class FakeMaxio : HttpMessageHandler
    {
        public readonly TaskCompletionSource<bool> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Creates;
        public bool FailCreate;
        public string? CollectionMethod;
        private string? _subscription;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("product_families/")) return Json("[{\"product\":{\"name\":\"Plan\",\"handle\":\"plan\",\"price_in_cents\":100,\"interval\":1,\"interval_unit\":\"month\"}}]");
            if (path == "/customers/lookup.json") return Json("{\"customer\":{\"id\":123}} ");
            if (path == "/subscriptions/lookup.json") return _subscription == null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Json(_subscription);
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref Creates);
                using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var sub = doc.RootElement.GetProperty("subscription");
                CollectionMethod = sub.GetProperty("payment_collection_method").GetString();
                var reference = sub.GetProperty("reference").GetString();
                Started.TrySetResult(true);
                await Release.Task.WaitAsync(cancellationToken);
                if (FailCreate) throw new HttpRequestException("Connection lost after dispatch");
                _subscription = JsonSerializer.Serialize(new { subscription = new { id = 42, reference, customer = new { id = 123 }, product = new { handle = "plan" }, state = "active" } });
                return Json(_subscription);
            }
            throw new InvalidOperationException($"Unexpected request: {request.Method} {path}");
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
