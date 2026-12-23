using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Configuration;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionServiceTests
{
    private static readonly ApplicationUser Shopper = new() { Id = "user-1", Email = "shopper@example.test" };
    private static readonly MaxioOptions Settings = new() { ApiKey = "test-key", BaseUrl = "https://example.test/", ProductFamilyHandle = "family" };

    private static SubscriptionService Create(FakeMaxio handler, string dbName)
    {
        var db = new AppIdentityDbContext(new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(dbName).Options);
        var maxio = new MaxioClient(new HttpClient(handler), Options.Create(Settings), NullLogger<MaxioClient>.Instance);
        return new SubscriptionService(maxio, db, Options.Create(Settings));
    }

    [TestMethod]
    public async Task BillingEndpointsRequireBearerAuthentication()
    {
        using var client = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions", new StringContent("{}", Encoding.UTF8, "application/json"))).StatusCode);
    }

    [TestMethod]
    public async Task ExistingJwtAuthenticationWorks()
    {
        using var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        var response = await client.DeleteAsync("api/catalog-items/0");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode, string.Join(", ", response.Headers.WwwAuthenticate));
    }

    [TestMethod]
    public void SqlMigrationCreatesReservationTable()
    {
        using var db = new AppIdentityDbContext(new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseSqlServer("Server=localhost;Database=ignored;User Id=ignored;Password=ignored;TrustServerCertificate=true").Options);
        var script = db.GetService<IMigrator>().GenerateScript();
        StringAssert.Contains(script, "CREATE TABLE [SubscriptionReservations]");
    }

    [TestMethod]
    public void ProductionRejectsDemoJwtKey()
    {
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new[]
        {
            new System.Collections.Generic.KeyValuePair<string, string?>("Jwt:SigningKey", AuthorizationConstants.JWT_SECRET_KEY)
        }).Build();
        Assert.ThrowsException<InvalidOperationException>(() => JwtSigningKey.Create(settings, false));
    }

    [TestMethod]
    public async Task LostResponseIsReconciledWithoutSendingAnotherSignup()
    {
        var handler = new FakeMaxio { LoseCreateResponse = true, CreateRemotely = true };
        var service = Create(handler, Guid.NewGuid().ToString());
        await Assert.ThrowsExceptionAsync<MaxioException>(() => service.Subscribe(Shopper, "pro", CancellationToken.None));
        var found = await service.Subscribe(Shopper, "pro", CancellationToken.None);
        Assert.AreEqual(42L, found.Id);
        Assert.AreEqual(1, handler.SignupRequests);
        Assert.AreEqual("remittance", handler.CollectionMethod);
    }

    [TestMethod]
    public async Task UnknownOutcomeRemainsReservedWhenLookupFindsNothing()
    {
        var handler = new FakeMaxio { LoseCreateResponse = true };
        var db = Guid.NewGuid().ToString();
        await Assert.ThrowsExceptionAsync<MaxioException>(() => Create(handler, db).Subscribe(Shopper, "pro", CancellationToken.None));
        await Assert.ThrowsExceptionAsync<SignupPendingException>(() => Create(handler, db).Subscribe(Shopper, "pro", CancellationToken.None));
        Assert.AreEqual(1, handler.SignupRequests);
    }

    [TestMethod]
    public async Task ValidationRejectionAllowsRetry()
    {
        var handler = new FakeMaxio { RejectCreate = true };
        var service = Create(handler, Guid.NewGuid().ToString());
        await Assert.ThrowsExceptionAsync<MaxioException>(() => service.Subscribe(Shopper, "pro", CancellationToken.None));
        handler.RejectCreate = false;
        var result = await service.Subscribe(Shopper, "pro", CancellationToken.None);
        Assert.AreEqual(42L, result.Id);
        Assert.AreEqual(2, handler.SignupRequests);
    }

    [TestMethod]
    public async Task DoesNotEnrollForOtherOrArchivedProducts()
    {
        var handler = new FakeMaxio();
        var service = Create(handler, Guid.NewGuid().ToString());
        await Assert.ThrowsExceptionAsync<InvalidPlanException>(() => service.Subscribe(Shopper, "foreign", CancellationToken.None));
        await Assert.ThrowsExceptionAsync<InvalidPlanException>(() => service.Subscribe(Shopper, "archived", CancellationToken.None));
        Assert.AreEqual(0, handler.SignupRequests);
    }

    private sealed class FakeMaxio : HttpMessageHandler
    {
        public bool LoseCreateResponse { get; set; }
        public bool CreateRemotely { get; set; }
        public bool RejectCreate { get; set; }
        public int SignupRequests { get; private set; }
        public string? CollectionMethod { get; private set; }
        private bool _exists;
        private string? _reference;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/products.json")) return Json("[{\"product\":{\"handle\":\"pro\",\"name\":\"Pro\",\"price_in_cents\":29900,\"interval\":1,\"interval_unit\":\"month\",\"product_family\":{\"handle\":\"family\"}}},{\"product\":{\"handle\":\"foreign\",\"product_family\":{\"handle\":\"elsewhere\"}}},{\"product\":{\"handle\":\"archived\",\"archived_at\":\"2020-01-01T00:00:00Z\",\"product_family\":{\"handle\":\"family\"}}}]");
            if (path == "/customers/lookup.json") return Json("{\"customer\":{\"id\":7,\"reference\":\"eshop-user-user-1\"}}");
            if (path == "/subscriptions/lookup.json") return _exists ? Subscription() : new HttpResponseMessage(HttpStatusCode.NotFound);
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                SignupRequests++;
                using var body = System.Text.Json.JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var item = body.RootElement.GetProperty("subscription");
                _reference = item.GetProperty("reference").GetString();
                CollectionMethod = item.GetProperty("payment_collection_method").GetString();
                if (RejectCreate) return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity);
                _exists = !LoseCreateResponse || CreateRemotely;
                return LoseCreateResponse ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : Subscription();
            }
            throw new InvalidOperationException("Unexpected Maxio request: " + path);
        }
        private HttpResponseMessage Subscription() => Json("{\"subscription\":{\"id\":42,\"reference\":\"" + _reference + "\",\"customer\":{\"id\":7},\"product\":{\"handle\":\"pro\"},\"state\":\"active\",\"product_price_in_cents\":29900}}");
        private static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK) { Content = new StringContent(value, Encoding.UTF8, "application/json") };
    }
}
