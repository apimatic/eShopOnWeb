using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionServiceTests
{
    [TestMethod]
    public void SqlMigrationIncludesDurableClaimsTable()
    {
        using var db = new AppIdentityDbContext(new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseSqlServer("Server=localhost;Database=unused;Integrated Security=true;TrustServerCertificate=true").Options);
        var script = db.GetService<IMigrator>().GenerateScript();
        StringAssert.Contains(script, "CREATE TABLE [BillingClaims]");
    }

    [TestMethod]
    public async Task LostResponsesAreReconciledWithoutRepeatingEitherWrite()
    {
        var handler = new BillingHandler { CustomerAppears = true, SubscriptionAppears = true };
        using var db = Context();
        var service = CreateService(handler, db);
        var user = User();

        var result = await service.Enroll(user, "plan", CancellationToken.None);
        var repeated = await service.Enroll(user, "plan", CancellationToken.None);

        Assert.IsFalse(result.Pending);
        Assert.AreEqual(123, result.Subscription!.Id);
        Assert.AreEqual(123, repeated.Subscription!.Id);
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(1, handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task UnknownCustomerOutcomeKeepsClaimAndDoesNotResend()
    {
        var handler = new BillingHandler();
        using var db = Context();
        var service = CreateService(handler, db);

        Assert.IsTrue((await service.Enroll(User(), "plan", CancellationToken.None)).Pending);
        Assert.IsTrue((await service.Enroll(User(), "plan", CancellationToken.None)).Pending);
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(0, handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task UnknownSubscriptionOutcomeKeepsClaimAndDoesNotResend()
    {
        var handler = new BillingHandler { CustomerAppears = true };
        using var db = Context();
        var service = CreateService(handler, db);

        Assert.IsTrue((await service.Enroll(User(), "plan", CancellationToken.None)).Pending);
        Assert.IsTrue((await service.Enroll(User(), "plan", CancellationToken.None)).Pending);
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(1, handler.SubscriptionWrites);
    }

    private static ApplicationUser User() => new() { Id = "test-user", UserName = "shopper", Email = "shopper@example.test" };
    private static AppIdentityDbContext Context() => new(new DbContextOptionsBuilder<AppIdentityDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static SubscriptionService CreateService(BillingHandler handler, AppIdentityDbContext db)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
            Retry = new RetryOptions { MaxRetries = 1 },
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        options.Server.Production.Us.BaseUrl = "https://example.test";
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), options);
        return new SubscriptionService(client, new MaxioSettings { ProductFamilyHandle = "family" }, db,
            NullLogger<SubscriptionService>.Instance);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public bool CustomerAppears { get; init; }
        public bool SubscriptionAppears { get; init; }
        public int CustomerWrites { get; private set; }
        public int SubscriptionWrites { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/products.json")) return Respond(HttpStatusCode.OK, "[{\"product\":{\"handle\":\"plan\",\"name\":\"Plan\"}}]");
            if (path == "/customers/lookup.json") return CustomerWrites > 0 && CustomerAppears
                ? Respond(HttpStatusCode.OK, "{\"customer\":{\"id\":42}}") : Respond(HttpStatusCode.NotFound, "{}");
            if (path == "/customers.json" && request.Method == HttpMethod.Post)
            {
                CustomerWrites++;
                throw new HttpRequestException("connection lost after customer write");
            }
            if (path == "/subscriptions/lookup.json") return SubscriptionWrites > 0 && SubscriptionAppears
                ? Respond(HttpStatusCode.OK, "{\"subscription\":{\"id\":123,\"state\":\"active\",\"product\":{\"handle\":\"plan\"}}}")
                : Respond(HttpStatusCode.NotFound, "{}");
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                SubscriptionWrites++;
                throw new HttpRequestException("connection lost after subscription write");
            }
            throw new InvalidOperationException("Unexpected request: " + path);
        }

        private static Task<HttpResponseMessage> Respond(HttpStatusCode status, string json) => Task.FromResult(
            new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }
}
