using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Extensions.Configuration;
using System.Collections.Generic;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionBillingTests
{
    [TestMethod]
    public async Task ExplicitBaseUrlIsUsedInsteadOfSubdomain()
    {
        var handler = new OverrideHandler();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "test-only",
            ["Maxio:Subdomain"] = "unused",
            ["Maxio:ProductFamilyHandle"] = "family",
            ["Maxio:BaseUrl"] = "https://override.invalid"
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSubscriptionBilling(config);
        services.AddHttpClient("SubscriptionBilling").ConfigurePrimaryHttpMessageHandler(() => handler);
        await using var provider = services.BuildServiceProvider();

        await provider.GetRequiredService<MaxioAdvancedBillingClient>().Sites.ReadSite();

        Assert.AreEqual("https://override.invalid/site.json", handler.Address);
    }

    [TestMethod]
    public void JwtVerifierUsesTheConfiguredSigningKey()
    {
        var options = ProgramTest.Services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>().Get(JwtBearerDefaults.AuthenticationScheme);
        var key = (SymmetricSecurityKey)options.TokenValidationParameters.IssuerSigningKey;
        Assert.IsTrue(Encoding.UTF8.GetString(key.Key) == ApiTokenHelper.TestSigningKey);
    }
    [TestMethod]
    public async Task ReconcilesBothWritesWhenConnectionFailsAfterProviderCommits()
    {
        var handler = new CommittedThenDisconnectedHandler();
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
            Logging = new() { LoggerFactory = NullLoggerFactory.Instance }
        });
        var options = new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new CatalogContext(options);
        var service = new SubscriptionBillingService(client, new BillingConfiguration { ProductFamilyHandle = "family" }, db,
            NullLogger<SubscriptionBillingService>.Instance);
        var user = new ApplicationUser { Id = "user-1", UserName = "shopper@example.test", Email = "shopper@example.test" };

        var result = await service.Subscribe(user, "plan", CancellationToken.None);

        Assert.AreEqual(42, result.Id);
        Assert.AreEqual("active", result.State);
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(1, handler.SubscriptionWrites);
        Assert.AreEqual(2, await db.BillingClaims.CountAsync(x => x.Complete));
    }

    [TestMethod]
    public async Task UnresolvedCustomerWriteRetainsClaimAndIsNotSentAgain()
    {
        var handler = new CommittedThenDisconnectedHandler { CustomerVisible = false };
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
            Logging = new() { LoggerFactory = NullLoggerFactory.Instance }
        });
        var options = new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new CatalogContext(options);
        var service = new SubscriptionBillingService(client, new BillingConfiguration { ProductFamilyHandle = "family" }, db,
            NullLogger<SubscriptionBillingService>.Instance);
        var user = new ApplicationUser { Id = "user-2", UserName = "shopper@example.test", Email = "shopper@example.test" };

        await Assert.ThrowsExceptionAsync<SdkConnectionException>(() => service.Subscribe(user, "plan", CancellationToken.None));
        await Assert.ThrowsExceptionAsync<BillingPendingException>(() => service.Subscribe(user, "plan", CancellationToken.None));
        Assert.AreEqual(1, handler.CustomerWrites);
        Assert.AreEqual(0, handler.SubscriptionWrites);
        Assert.AreEqual(1, await db.BillingClaims.CountAsync(x => !x.Complete));
    }

    private sealed class CommittedThenDisconnectedHandler : HttpMessageHandler
    {
        public int CustomerWrites { get; private set; }
        public int SubscriptionWrites { get; private set; }
        public bool CustomerVisible { get; init; } = true;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json", StringComparison.Ordinal))
            {
                CustomerWrites++;
                throw new HttpRequestException("Connection lost after commit");
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
            {
                SubscriptionWrites++;
                throw new HttpRequestException("Connection lost after commit");
            }
            if (path.Contains("/product_families/")) return Json("[{\"product\":{\"handle\":\"plan\",\"name\":\"Plan\",\"price_in_cents\":2900}}]");
            if (path == "/site.json") return Json("{\"site\":{\"relationship_invoicing_enabled\":true}}");
            if (path == "/customers/lookup.json") return CustomerWrites == 0 || !CustomerVisible ? NotFound() : Json("{\"customer\":{\"id\":7}}");
            if (path == "/subscriptions/lookup.json") return SubscriptionWrites == 0 ? NotFound() :
                Json("{\"subscription\":{\"id\":42,\"state\":\"active\",\"product_price_in_cents\":2900,\"customer\":{\"id\":7},\"product\":{\"handle\":\"plan\"}}}");
            throw new InvalidOperationException("Unexpected SDK request: " + path);
        }

        private static Task<HttpResponseMessage> Json(string json) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        private static Task<HttpResponseMessage> NotFound() => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
        { Content = new StringContent("{}", Encoding.UTF8, "application/json") });
    }

    private sealed class OverrideHandler : HttpMessageHandler
    {
        public string? Address { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Address = request.RequestUri!.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent("{\"site\":{}}", Encoding.UTF8, "application/json") });
        }
    }
}
