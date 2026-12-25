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
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionRecoveryTests
{
    [TestMethod]
    public async Task LostCustomerAndSubscriptionResponsesAreReconciledWithoutResending()
    {
        var provider = new Provider { LoseCustomerResponse = true, LoseSubscriptionResponse = true };
        using var db = Database();
        var service = Service(db, provider);
        var result = await service.Subscribe(User(), "plan", CancellationToken.None);
        var again = await service.Subscribe(User(), "plan", CancellationToken.None);
        Assert.AreEqual(42, result.Id);
        Assert.AreEqual(result.Id, again.Id);
        Assert.AreEqual(1, provider.CustomerWrites);
        Assert.AreEqual(1, provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task UnknownSubscriptionRemainsPendingAndIsNeverResent()
    {
        var provider = new Provider { LoseSubscriptionResponse = true, HideSubscription = true };
        using var db = Database();
        var service = Service(db, provider);
        await Assert.ThrowsExceptionAsync<BillingPendingException>(() => service.Subscribe(User(), "plan", CancellationToken.None));
        await Assert.ThrowsExceptionAsync<BillingPendingException>(() => service.Subscribe(User(), "plan", CancellationToken.None));
        provider.HideSubscription = false;
        Assert.AreEqual(42, (await service.Subscribe(User(), "plan", CancellationToken.None)).Id);
        Assert.AreEqual(1, provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task SimultaneousFirstEnrollmentsCreateOnlyOneCustomerAndSubscription()
    {
        var provider = new Provider { PauseCustomer = true };
        var options = new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        using var db1 = new CatalogContext(options);
        using var db2 = new CatalogContext(options);
        var first = Service(db1, provider).Subscribe(User(), "plan", CancellationToken.None);
        await provider.CustomerArrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await Assert.ThrowsExceptionAsync<BillingPendingException>(() => Service(db2, provider).Subscribe(User(), "plan", CancellationToken.None));
        }
        finally { provider.ContinueCustomer.TrySetResult(true); }
        Assert.AreEqual(42, (await first).Id);
        Assert.AreEqual(1, provider.CustomerWrites);
        Assert.AreEqual(1, provider.SubscriptionWrites);
    }

    private static CatalogContext Database() => new(new DbContextOptionsBuilder<CatalogContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private static ApplicationUser User() => new() { Id = "user", UserName = "shopper", Email = "shopper@example.test" };
    private static SubscriptionService Service(CatalogContext db, Provider provider)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
            Retry = RetryOptions.Disabled(),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false }
        };
        options.Server.Production.Us.BaseUrl = "https://example.test";
        return new SubscriptionService(new MaxioAdvancedBillingClient(new HttpClient(provider), options),
            new BillingSettings { ProductFamilyHandle = "family" }, db, new TestEnvironment());
    }

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "Tests";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class Provider : HttpMessageHandler
    {
        public bool LoseCustomerResponse { get; init; }
        public bool LoseSubscriptionResponse { get; init; }
        public bool HideSubscription { get; set; }
        public bool PauseCustomer { get; init; }
        public TaskCompletionSource<bool> CustomerArrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> ContinueCustomer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int CustomerWrites { get; private set; }
        public int SubscriptionWrites { get; private set; }
        private bool _customerExists;
        private bool _subscriptionExists;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/products.json", StringComparison.Ordinal))
                return await Reply("[{\"product\":{\"handle\":\"plan\",\"name\":\"Plan\",\"price_in_cents\":100}}]");
            if (path == "/site.json") return await Reply("{\"site\":{\"test\":true,\"relationship_invoicing_enabled\":true}}");
            if (path == "/customers/lookup.json") return await (_customerExists ? Reply("{\"customer\":{\"id\":21}}") : Missing());
            if (path == "/customers.json" && request.Method == HttpMethod.Post)
            {
                CustomerWrites++;
                if (PauseCustomer) { CustomerArrived.TrySetResult(true); await ContinueCustomer.Task.WaitAsync(ct); }
                _customerExists = true;
                if (LoseCustomerResponse) throw new HttpRequestException("response lost");
                return await Reply("{\"customer\":{\"id\":21}}");
            }
            if (path == "/subscriptions/lookup.json") return await (_subscriptionExists && !HideSubscription ? Subscription() : Missing());
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                SubscriptionWrites++;
                _subscriptionExists = true;
                if (LoseSubscriptionResponse) throw new HttpRequestException("response lost");
                return await Subscription();
            }
            throw new InvalidOperationException("Unexpected SDK request: " + path);
        }

        private static Task<HttpResponseMessage> Subscription() => Reply("{\"subscription\":{\"id\":42,\"state\":\"active\",\"product\":{\"handle\":\"plan\"}}}");
        private static Task<HttpResponseMessage> Missing() => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        private static Task<HttpResponseMessage> Reply(string json) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }
}
