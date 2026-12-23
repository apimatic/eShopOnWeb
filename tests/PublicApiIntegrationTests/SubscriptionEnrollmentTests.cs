using System;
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
public class SubscriptionEnrollmentTests
{
    private static readonly ApplicationUser User = new() { Id = "test-user", Email = "person@example.test" };

    [TestMethod]
    public void SqlMigrationCreatesUniqueEnrollmentReservation()
    {
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>().UseSqlServer("Server=localhost;Database=Unused;Trusted_Connection=True;TrustServerCertificate=True").Options;
        using var db = new AppIdentityDbContext(options);
        var script = db.GetService<IMigrator>().GenerateScript();
        StringAssert.Contains(script, "CREATE TABLE [SubscriptionEnrollments]");
        StringAssert.Contains(script, "CREATE UNIQUE INDEX [IX_SubscriptionEnrollments_UserId_ProductHandle]");
    }

    [TestMethod]
    public async Task LostResponseIsReconciledWithoutAnotherCreate()
    {
        var handler = new FakeMaxio { LoseResponse = true, PersistBeforeFailure = true };
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var gate = new EnrollmentLock();
        using var firstDb = new AppIdentityDbContext(options);
        var first = CreateService(handler, firstDb, gate);
        await Assert.ThrowsExceptionAsync<HttpRequestException>(() => first.Subscribe(User, "test-plan", CancellationToken.None));

        using var secondDb = new AppIdentityDbContext(options);
        var result = await CreateService(handler, secondDb, gate).Subscribe(User, "test-plan", CancellationToken.None);
        Assert.AreEqual(123L, result!.Id);
        Assert.AreEqual(1, handler.CreateCount);
    }

    [TestMethod]
    public async Task UnknownOutcomeIsNotResentWhenLookupDoesNotFindIt()
    {
        var handler = new FakeMaxio { LoseResponse = true, PersistBeforeFailure = false };
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var gate = new EnrollmentLock();
        using var firstDb = new AppIdentityDbContext(options);
        await Assert.ThrowsExceptionAsync<HttpRequestException>(() => CreateService(handler, firstDb, gate).Subscribe(User, "test-plan", CancellationToken.None));

        using var secondDb = new AppIdentityDbContext(options);
        var result = await CreateService(handler, secondDb, gate).Subscribe(User, "test-plan", CancellationToken.None);
        Assert.IsNull(result);
        Assert.AreEqual(1, handler.CreateCount);
    }

    private static SubscriptionService CreateService(FakeMaxio handler, AppIdentityDbContext db, EnrollmentLock gate)
    {
        var http = new HttpClient(handler, disposeHandler: false);
        var settings = Options.Create(new MaxioOptions { ApiKey = "test-key", BaseUrl = "http://localhost/", ProductFamilyHandle = "family" });
        return new SubscriptionService(new MaxioClient(http, settings), db, gate);
    }

    private sealed class FakeMaxio : HttpMessageHandler
    {
        public bool LoseResponse { get; set; }
        public bool PersistBeforeFailure { get; set; }
        public int CreateCount { get; private set; }
        private string? _created;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/site.json") return Json("{\"site\":{\"currency\":\"USD\",\"relationship_invoicing_enabled\":true}}");
            if (path.EndsWith("/products.json")) return Json("[{\"product\":{\"handle\":\"test-plan\",\"name\":\"Test\",\"price_in_cents\":100,\"interval\":1,\"interval_unit\":\"month\"}}]");
            if (path == "/customers/lookup.json") return Json("{\"customer\":{\"id\":42,\"reference\":\"eshop-user-test-user\"}}");
            if (path == "/subscriptions/lookup.json") return _created == null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Json(_created);
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                CreateCount++;
                using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var body = json.RootElement.GetProperty("subscription");
                Assert.AreEqual("remittance", body.GetProperty("payment_collection_method").GetString());
                var reference = body.GetProperty("reference").GetString();
                var response = "{\"subscription\":{\"id\":123,\"reference\":\"" + reference + "\",\"customer\":{\"id\":42},\"product\":{\"handle\":\"test-plan\"}}}";
                if (!LoseResponse || PersistBeforeFailure) _created = response;
                if (LoseResponse) throw new HttpRequestException("Simulated lost response");
                return Json(response);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
