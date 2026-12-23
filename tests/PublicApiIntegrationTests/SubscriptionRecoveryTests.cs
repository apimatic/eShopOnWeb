using System;
using System.Net;
using System.Net.Http;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionRecoveryTests
{
    [TestMethod]
    public async Task ConfiguredBaseUrlOverridesSiteAddress()
    {
        var handler = new CaptureHandler();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "test", ["Maxio:Subdomain"] = "ignored", ["Maxio:ProductFamilyHandle"] = "family",
            ["Maxio:BaseUrl"] = "https://sandbox.example.test/proxy"
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMaxioSubscriptions(config);
        services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => handler);
        using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<MaxioAdvancedBillingClient>();
        await client.ProductFamilies.ListProductsForProductFamily(new MaxioAdvancedBilling.Requests.ProductFamilies.ListProductsForProductFamilyRequest { ProductFamilyId = "handle:family" });
        Assert.AreEqual("sandbox.example.test", handler.Uri!.Host);
        Assert.IsTrue(handler.Uri.AbsolutePath.StartsWith("/proxy/", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task LostCreateResponsesAreReconciledAndNeverResent()
    {
        var handler = new LostResponseHandler();
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
            Retry = RetryOptions.Disabled(),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        });
        var options = new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var user = new ApplicationUser { Id = "test-user", UserName = "shopper", Email = "shopper@example.test" };
        await using (var db = new CatalogContext(options))
        {
            var service = new SubscriptionService(client, new MaxioSettings("test", "test", "family", null), db);
            var subscription = await service.Subscribe(user, "test-plan", CancellationToken.None);
            Assert.AreEqual(456, subscription.Id);
        }
        await using (var db = new CatalogContext(options))
        {
            var service = new SubscriptionService(client, new MaxioSettings("test", "test", "family", null), db);
            var repeated = await service.Subscribe(user, "test-plan", CancellationToken.None);
            Assert.AreEqual(456, repeated.Id);
        }
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(1, handler.SubscriptionWrites);
    }

    private sealed class LostResponseHandler : HttpMessageHandler
    {
        public int CustomerWrites;
        public int SubscriptionWrites;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("product_families")) return Reply(HttpStatusCode.OK, "[{\"product\":{\"id\":1,\"name\":\"Test\",\"handle\":\"test-plan\",\"price_in_cents\":1000,\"interval\":1,\"interval_unit\":\"month\"}}]");
            if (path.EndsWith("/customers/lookup.json")) return CustomerWrites == 0 ? Reply(HttpStatusCode.NotFound, "{}") : Reply(HttpStatusCode.OK, "{\"customer\":{\"id\":123}}");
            if (path.EndsWith("/customers.json")) { Interlocked.Increment(ref CustomerWrites); throw new HttpRequestException("response lost after customer creation"); }
            if (path.EndsWith("/subscriptions/lookup.json")) return SubscriptionWrites == 0 ? Reply(HttpStatusCode.NotFound, "{}") : Reply(HttpStatusCode.OK, "{\"subscription\":{\"id\":456,\"product\":{\"name\":\"Test\",\"handle\":\"test-plan\"},\"product_price_in_cents\":1000,\"state\":\"active\"}}");
            if (path.EndsWith("/subscriptions.json")) { Interlocked.Increment(ref SubscriptionWrites); throw new HttpRequestException("response lost after subscription creation"); }
            throw new InvalidOperationException("Unexpected request");
        }
        private static Task<HttpResponseMessage> Reply(HttpStatusCode status, string json) => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") });
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        public Uri? Uri;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", System.Text.Encoding.UTF8, "application/json") });
        }
    }
}
