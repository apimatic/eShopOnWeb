using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public sealed class MaxioSubscriptionServiceTests
{
    [TestMethod]
    public async Task UnknownCustomerWriteIsReconciledAndNotSentAgain()
    {
        var handler = new UnknownSubscriptionWriteHandler(failCustomerWrite: true);
        var client = CreateTestClient(handler);
        var (provider, dbContext) = await CreateIdentityStoreAsync();
        using (provider)
        {
            var service = CreateService(client, dbContext, provider);

            await Assert.ThrowsExceptionAsync<SubscriptionPendingException>(() =>
                service.SubscribeAsync("test-user-id", "test-plan", CancellationToken.None));

            var claim = await dbContext.MaxioCustomerLinks.SingleAsync();
            Assert.AreEqual(MaxioBillingClaimState.Pending, claim.State);
            Assert.AreEqual(1, handler.CustomerPostCount);

            await Assert.ThrowsExceptionAsync<SubscriptionPendingException>(() =>
                service.SubscribeAsync("test-user-id", "test-plan", CancellationToken.None));

            Assert.AreEqual(1, handler.CustomerPostCount);
        }
    }

    [TestMethod]
    public async Task UnknownSubscriptionWriteIsReconciledAndNotSentAgain()
    {
        var handler = new UnknownSubscriptionWriteHandler();
        var client = CreateTestClient(handler);
        var (provider, dbContext) = await CreateIdentityStoreAsync();
        using (provider)
        {
            var service = CreateService(client, dbContext, provider);

            await Assert.ThrowsExceptionAsync<SubscriptionPendingException>(() =>
                service.SubscribeAsync("test-user-id", "test-plan", CancellationToken.None));

            var claim = await dbContext.MaxioSubscriptionClaims.SingleAsync();
            Assert.AreEqual(MaxioBillingClaimState.Pending, claim.State);
            Assert.AreEqual(1, handler.SubscriptionPostCount);

            await Assert.ThrowsExceptionAsync<SubscriptionPendingException>(() =>
                service.SubscribeAsync("test-user-id", "test-plan", CancellationToken.None));

            Assert.AreEqual(1, handler.SubscriptionPostCount);
        }
    }

    private static MaxioAdvancedBillingClient CreateTestClient(HttpMessageHandler handler)
    {
        var httpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-only", Password = "x" },
            Retry = new RetryOptions { MaxRetries = 1 },
            Timeout = TimeSpan.FromSeconds(2),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        options.Server.Production.Us.BaseUrl = "https://maxio.test";
        return new MaxioAdvancedBillingClient(httpClient, options);
    }

    private static async Task<(ServiceProvider Provider, AppIdentityDbContext DbContext)> CreateIdentityStoreAsync()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppIdentityDbContext>(db =>
            db.UseInMemoryDatabase("MaxioSubscriptionServiceTests-" + Guid.NewGuid()));
        services.AddIdentityCore<ApplicationUser>().AddEntityFrameworkStores<AppIdentityDbContext>();
        var provider = services.BuildServiceProvider();
        var dbContext = provider.GetRequiredService<AppIdentityDbContext>();
        await dbContext.Database.EnsureCreatedAsync();
        dbContext.Users.Add(new ApplicationUser
        {
            Id = "test-user-id",
            UserName = "buyer@example.test",
            Email = "buyer@example.test"
        });
        await dbContext.SaveChangesAsync();
        return (provider, dbContext);
    }

    private static MaxioSubscriptionService CreateService(
        MaxioAdvancedBillingClient client,
        AppIdentityDbContext dbContext,
        ServiceProvider provider) => new(
            client,
            dbContext,
            provider.GetRequiredService<UserManager<ApplicationUser>>(),
            Options.Create(new MaxioBillingSettings
            {
                ApiKey = "test-only",
                Subdomain = "test-site",
                ProductFamilyHandle = "test-family"
            }),
            NullLogger<MaxioSubscriptionService>.Instance);

    private sealed class UnknownSubscriptionWriteHandler : HttpMessageHandler
    {
        private readonly bool _failCustomerWrite;
        private bool _customerCreated;
        public int SubscriptionPostCount { get; private set; }
        public int CustomerPostCount { get; private set; }

        public UnknownSubscriptionWriteHandler(bool failCustomerWrite = false)
        {
            _failCustomerWrite = failCustomerWrite;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;

            if (request.Method == HttpMethod.Get && path.EndsWith("/products.json", StringComparison.Ordinal))
            {
                return Task.FromResult(Json(HttpStatusCode.OK,
                    """[{"product":{"id":1,"handle":"test-plan","name":"Test Plan","price_in_cents":29900,"interval":1,"interval_unit":"month"}}]"""));
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json", StringComparison.Ordinal))
            {
                return Task.FromResult(_customerCreated
                    ? Json(HttpStatusCode.OK, """{"customer":{"id":123,"reference":"eshop-user-test"}}""")
                    : new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json", StringComparison.Ordinal))
            {
                CustomerPostCount++;
                if (_failCustomerWrite)
                {
                    throw new HttpRequestException("Simulated connection loss after the provider may have received the write.");
                }

                _customerCreated = true;
                return Task.FromResult(Json(HttpStatusCode.Created,
                    """{"customer":{"id":123,"reference":"eshop-user-test"}}"""));
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions/lookup.json", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
            {
                SubscriptionPostCount++;
                throw new HttpRequestException("Simulated connection loss after the provider may have received the write.");
            }

            throw new InvalidOperationException($"Unexpected SDK request: {request.Method} {path}");
        }

        private static HttpResponseMessage Json(HttpStatusCode statusCode, string json) => new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }
}
