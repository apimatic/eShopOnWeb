using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using System.Linq;

namespace PublicApiIntegrationTests.SubscriptionTests;

[TestClass]
public class EnrollmentTests
{
    [TestMethod]
    public void SigningAndValidationUseSameKey()
    {
        using var client = ProgramTest.NewClient;
        var services = ProgramTest.Services;
        var config = services.GetRequiredService<IConfiguration>();
        var actual = (SymmetricSecurityKey)services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get("Bearer").TokenValidationParameters.IssuerSigningKey;
        var expected = Encoding.UTF8.GetBytes(config["Jwt:SigningKey"] ?? Microsoft.eShopWeb.ApplicationCore.Constants.AuthorizationConstants.JWT_SECRET_KEY);
        Assert.IsTrue(expected.SequenceEqual(actual.Key));
    }
    [TestMethod]
    public void IdentityMigrationCreatesEnrollmentTable()
    {
        using var db = new AppIdentityDbContext(new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseSqlServer("Server=localhost;Database=Test;User Id=test;Password=test;TrustServerCertificate=True").Options);
        var script = db.GetService<IMigrator>().GenerateScript();
        StringAssert.Contains(script, "CREATE TABLE [SubscriptionEnrollments]");
    }

    [TestMethod]
    public async Task LostResponseIsRecoveredWithoutSendingAnotherSignup()
    {
        var fake = new BillingHandler { LoseResponse = true, SaveSubscription = true };
        await using var db = NewDb();
        var service = NewService(db, fake);
        var user = new ApplicationUser { Id = "test-user", Email = "shopper@example.test" };
        await Assert.ThrowsExceptionAsync<HttpRequestException>(() => service.SubscribeAsync(user, "plan", CancellationToken.None));
        var recovered = await service.SubscribeAsync(user, "plan", CancellationToken.None);
        Assert.AreEqual(42L, recovered.Id);
        Assert.AreEqual(1, fake.SignupCalls);
        Assert.AreEqual("remittance", fake.CollectionMethod);
        Assert.AreEqual(fake.Reference, fake.UniquenessToken);
    }

    [TestMethod]
    public async Task UnknownOutcomeIsNotRepeatedWhenLookupFindsNothing()
    {
        var fake = new BillingHandler { LoseResponse = true };
        await using var db = NewDb();
        var service = NewService(db, fake);
        var user = new ApplicationUser { Id = "test-user", Email = "shopper@example.test" };
        await Assert.ThrowsExceptionAsync<HttpRequestException>(() => service.SubscribeAsync(user, "plan", CancellationToken.None));
        await Assert.ThrowsExceptionAsync<EnrollmentPendingException>(() => service.SubscribeAsync(user, "plan", CancellationToken.None));
        Assert.AreEqual(1, fake.SignupCalls);
    }

    [TestMethod]
    public async Task UnlistedPlanDoesNotCreateCustomerOrSubscription()
    {
        var fake = new BillingHandler();
        await using var db = NewDb();
        var service = NewService(db, fake);
        var user = new ApplicationUser { Id = "test-user", Email = "shopper@example.test" };
        await Assert.ThrowsExceptionAsync<UnknownPlanException>(() => service.SubscribeAsync(user, "other", CancellationToken.None));
        Assert.AreEqual(0, fake.CustomerLookups);
        Assert.AreEqual(0, fake.SignupCalls);
    }

    [TestMethod]
    public async Task StatementSiteUsesInvoiceCollection()
    {
        var fake = new BillingHandler { RelationshipInvoicing = false };
        await using var db = NewDb();
        var service = NewService(db, fake);
        var user = new ApplicationUser { Id = "test-user", Email = "shopper@example.test" };
        await service.SubscribeAsync(user, "plan", CancellationToken.None);
        Assert.AreEqual("invoice", fake.CollectionMethod);
    }

    private static AppIdentityDbContext NewDb() => new(new DbContextOptionsBuilder<AppIdentityDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static SubscriptionService NewService(AppIdentityDbContext db, BillingHandler handler) => new(db,
        new MaxioClient(new HttpClient(handler), Options.Create(new MaxioOptions
        { ApiKey = "test-key", BaseUrl = "https://example.test/", ProductFamilyHandle = "family" })));

    private sealed class BillingHandler : HttpMessageHandler
    {
        public bool LoseResponse { get; init; }
        public bool SaveSubscription { get; init; }
        public bool RelationshipInvoicing { get; init; } = true;
        public int SignupCalls { get; private set; }
        public int CustomerLookups { get; private set; }
        public string? Reference { get; private set; }
        public string? UniquenessToken { get; private set; }
        public string? CollectionMethod { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/site.json") return Json("{\"site\":{\"currency\":\"USD\",\"relationship_invoicing_enabled\":" + (RelationshipInvoicing ? "true" : "false") + "}}");
            if (path.Contains("product_families")) return Json("[{\"product\":{\"handle\":\"plan\",\"name\":\"Plan\",\"price_in_cents\":2900,\"interval\":1,\"interval_unit\":\"month\"}}]");
            if (path == "/customers/lookup.json") { CustomerLookups++; return Json("{\"customer\":{\"id\":7}}"); }
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                SignupCalls++;
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
                Reference = body["subscription"]!["reference"]!.GetValue<string>();
                UniquenessToken = body["uniqueness_token"]!.GetValue<string>();
                CollectionMethod = body["subscription"]!["payment_collection_method"]!.GetValue<string>();
                if (LoseResponse) throw new HttpRequestException("Response lost");
                return Json(Subscription());
            }
            if (path == "/subscriptions/lookup.json") return SaveSubscription ? Json(Subscription()) : new HttpResponseMessage(HttpStatusCode.NotFound);
            throw new InvalidOperationException("Unexpected billing request: " + path);
        }

        private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        private static string Subscription() => "{\"subscription\":{\"id\":42,\"customer\":{\"id\":7},\"product\":{\"handle\":\"plan\",\"name\":\"Plan\"},\"product_price_in_cents\":2900,\"state\":\"active\",\"payment_collection_method\":\"remittance\",\"current_period_ends_at\":\"2027-02-01T00:00:00Z\"}}";
    }
}
