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

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class EnrollmentTests
{
    [TestMethod]
    public async Task UnknownCreateOutcomeIsNeverSubmittedTwice()
    {
        var handler = new BillingHandler();
        var client = new MaxioClient(new HttpClient(handler), Options.Create(new MaxioOptions
        { ApiKey = "test-key", Subdomain = "test", ProductFamilyHandle = "family" }));
        var dbOptions = new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var user = new ApplicationUser { Id = "user-1", UserName = "a@example.test", Email = "a@example.test" };
        await using (var db = new AppIdentityDbContext(dbOptions))
        {
            var service = new SubscriptionService(client, db);
            await Assert.ThrowsExceptionAsync<HttpRequestException>(() => service.SubscribeAsync(user, "plan", CancellationToken.None));
        }
        await using (var db = new AppIdentityDbContext(dbOptions))
        {
            var service = new SubscriptionService(client, db);
            await Assert.ThrowsExceptionAsync<EnrollmentPendingException>(() => service.SubscribeAsync(user, "plan", CancellationToken.None));
        }
        Assert.AreEqual(1, handler.CreateAttempts);
    }

    [TestMethod]
    public async Task SubscriptionEndpointsRequireBearerToken()
    {
        using var client = ProgramTest.NewClient;
        foreach (var route in new[] { "api/subscription-plans", "api/my-subscriptions" })
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(route)).StatusCode);
        using var content = new StringContent("{\"productHandle\":\"plan\"}", Encoding.UTF8, "application/json");
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions", content)).StatusCode);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public int CreateAttempts { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/site.json") return Respond("{\"site\":{\"currency\":\"USD\"}}");
            if (path == "/products.json") return Respond("[{\"product\":{\"handle\":\"plan\",\"name\":\"Plan\",\"price_in_cents\":100,\"interval\":1,\"interval_unit\":\"month\",\"product_family\":{\"handle\":\"family\"}}}]");
            if (path == "/customers/lookup.json") return Respond("{\"customer\":{\"id\":1}}");
            if (path == "/subscriptions/lookup.json") return Respond("{}", HttpStatusCode.NotFound);
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                CreateAttempts++;
                throw new HttpRequestException("Simulated timeout after dispatch");
            }
            throw new InvalidOperationException("Unexpected request: " + path);
        }
        private static Task<HttpResponseMessage> Respond(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }
}
