using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.AspNetCore.Authentication.JwtBearer;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionEnrollmentTests
{
    [TestMethod]
    public async Task IssuedTokenIsAcceptedByJwtHandler()
    {
        var configuration = ProgramTest.Services.GetRequiredService<IConfiguration>();
        var options = ProgramTest.Services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get("Bearer");
        var signingKey = (Microsoft.IdentityModel.Tokens.SymmetricSecurityKey)options.TokenValidationParameters.IssuerSigningKey;
        Assert.IsTrue(configuration["Authentication:JwtKey"] == Encoding.UTF8.GetString(signingKey.Key), "JWT signing and validation keys differ.");
        using var client = ProgramTest.NewClient;
        var token = ApiTokenHelper.GetNormalUserToken();
        new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().ValidateToken(token, options.TokenValidationParameters, out _);
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        using var response = await client.PostAsJsonAsync("api/catalog-items", new { });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode, $"{response.RequestMessage?.RequestUri} {string.Join(",", response.Headers.WwwAuthenticate)}");
    }

    [TestMethod]
    public async Task SubscriptionEndpointsRequireAuthentication()
    {
        using var client = ProgramTest.NewClient;
        using var plans = await client.GetAsync("api/subscription-plans");
        using var mine = await client.GetAsync("api/my-subscriptions");
        using var subscribe = await client.PostAsJsonAsync("api/subscriptions", new { productHandle = "plan" });
        Assert.AreEqual(HttpStatusCode.Unauthorized, plans.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, mine.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, subscribe.StatusCode);
    }

    [TestMethod]
    public async Task LostCreateResponseIsReconciledWithoutAnotherPost()
    {
        var handler = new BillingHandler { LoseCreateResponse = true };
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var user = new ApplicationUser { Id = "test-user", Email = "customer@example.test" };
        await using (var db = new AppIdentityDbContext(options))
        {
            var service = CreateService(db, handler);
            await Assert.ThrowsExceptionAsync<HttpRequestException>(() => service.Subscribe(user, "plan", CancellationToken.None));
        }
        await using (var db = new AppIdentityDbContext(options))
        {
            var service = CreateService(db, handler);
            var result = await service.Subscribe(user, "plan", CancellationToken.None);
            Assert.AreEqual(42L, result!.Id);
            Assert.AreEqual(1, handler.CreateCount);
        }
    }

    [TestMethod]
    public async Task MissingLookupAfterUncertainResponseDoesNotResubmit()
    {
        var handler = new BillingHandler { LoseCreateResponse = true, LookupMissing = true };
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var user = new ApplicationUser { Id = "test-user", Email = "customer@example.test" };
        await using var db = new AppIdentityDbContext(options);
        var service = CreateService(db, handler);
        await Assert.ThrowsExceptionAsync<HttpRequestException>(() => service.Subscribe(user, "plan", CancellationToken.None));
        Assert.IsNull(await service.Subscribe(user, "plan", CancellationToken.None));
        Assert.AreEqual(1, handler.CreateCount);
    }

    [TestMethod]
    public async Task RejectsPlanOutsideConfiguredFamilyBeforeCreatingCustomer()
    {
        var handler = new BillingHandler();
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new AppIdentityDbContext(options);
        await Assert.ThrowsExceptionAsync<UnknownPlanException>(() => CreateService(db, handler).Subscribe(new ApplicationUser { Id = "u", Email = "customer@example.test" }, "other", CancellationToken.None));
        Assert.AreEqual(0, handler.CustomerRequests);
    }

    private static SubscriptionService CreateService(AppIdentityDbContext db, BillingHandler handler)
    {
        var settings = Options.Create(new MaxioSettings { ApiKey = "test", Subdomain = "example", ProductFamilyHandle = "family" });
        var http = new HttpClient(handler, false) { BaseAddress = new Uri("https://example.test/") };
        return new SubscriptionService(new MaxioClient(http, settings), db, settings);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public bool LoseCreateResponse { get; set; }
        public bool LookupMissing { get; set; }
        public int CreateCount { get; private set; }
        public int CustomerRequests { get; private set; }
        private string? _reference;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/site.json") return Json("{\"site\":{\"currency\":\"USD\",\"relationship_invoicing_enabled\":true}}");
            if (path == "/product_families/handle:family/products.json") return Json("[{\"product\":{\"handle\":\"plan\",\"price_in_cents\":2900,\"interval\":1,\"interval_unit\":\"month\"}}]");
            if (path == "/customers/lookup.json") { CustomerRequests++; return Json("{\"customer\":{\"id\":7}}"); }
            if (path == "/subscriptions/lookup.json")
                return _reference == null || LookupMissing ? new HttpResponseMessage(HttpStatusCode.NotFound) : Subscription(_reference);
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                CreateCount++;
                using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                _reference = document.RootElement.GetProperty("subscription").GetProperty("reference").GetString();
                if (LoseCreateResponse) throw new HttpRequestException("simulated lost response");
                return Subscription(_reference!);
            }
            throw new InvalidOperationException("Unexpected request: " + path);
        }
        private static HttpResponseMessage Subscription(string reference) => Json(JsonSerializer.Serialize(new { subscription = new { id = 42, reference, state = "active", customer = new { id = 7 }, product = new { handle = "plan" }, product_price_in_cents = 2900, currency = "USD" } }));
        private static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK) { Content = new StringContent(value, Encoding.UTF8, "application/json") };
    }
}
