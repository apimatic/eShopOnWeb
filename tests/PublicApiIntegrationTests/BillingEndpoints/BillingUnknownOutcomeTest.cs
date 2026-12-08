using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// A write whose connection fails AFTER Maxio acted on it. The handler forwards the real request to the
/// sandbox and then throws, so the service must settle the outcome by re-reading Maxio (not report a failure,
/// and not send the write twice).
/// </summary>
[TestClass]
public class BillingUnknownOutcomeTest
{
    private sealed class DropAfterSend : DelegatingHandler
    {
        public ConcurrentBag<string> Writes { get; } = new();
        public string? FailPathContains { get; set; }
        public bool DropReconciliation { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (DropReconciliation && request.Method == HttpMethod.Get && path.Contains("subscriptions/lookup"))
                throw new HttpRequestException("connection reset (reconciliation)");
            var response = await base.SendAsync(request, ct);
            if (request.Method != HttpMethod.Get)
            {
                Writes.Add($"{request.Method} {path}");
                if (FailPathContains != null && path.Contains(FailPathContains))
                {
                    response.Dispose();
                    throw new HttpRequestException("connection reset after the request was sent");
                }
            }
            return response;
        }
    }

    private static BillingService Build(DropAfterSend handler, string dbName)
    {
        var config = new ConfigurationBuilder().AddUserSecrets(typeof(Program).Assembly).AddEnvironmentVariables().Build();
        var s = config.GetSection("Maxio").Get<MaxioSettings>()!;
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!, Password = "x" },
            Environment = ServerEnvironment.Us,
            Timeout = TimeSpan.FromSeconds(8),
        };
        options.Server.Production.Us.Site = s.Subdomain!;
        handler.InnerHandler = new SocketsHttpHandler();
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, options);
        var db = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(dbName).Options);
        return new BillingService(client, db, null!, NullLogger<BillingService>.Instance);
    }

    [TestMethod]
    public async Task SubscribeWhoseConnectionDropsAfterMaxioActedIsSettledByReReading()
    {
        var handler = new DropAfterSend();
        var service = Build(handler, nameof(SubscribeWhoseConnectionDropsAfterMaxioActedIsSettledByReReading));
        var user = $"unknown-{DateTime.UtcNow:yyMMddHHmmss}@example.com";

        var plans = await service.ListPlans(CancellationToken.None);
        var plan = plans.Plans.First();

        handler.FailPathContains = "/subscriptions.json";
        var dto = await service.Subscribe(user, plan.Handle, CancellationToken.None);

        Assert.AreEqual(plan.Handle, dto.PlanHandle);
        Assert.IsTrue(dto.SubscriptionId > 0);
        // the SDK did not resend the write
        Assert.AreEqual(1, handler.Writes.Count(w => w.EndsWith("/subscriptions.json")));
    }

    [TestMethod]
    public async Task UnknownOutcomeThatCannotBeSettledIsAFiveXx()
    {
        var handler = new DropAfterSend();
        var service = Build(handler, nameof(UnknownOutcomeThatCannotBeSettledIsAFiveXx));
        var user = $"unknown2-{DateTime.UtcNow:yyMMddHHmmss}@example.com";
        var plan = (await service.ListPlans(CancellationToken.None)).Plans.First();

        handler.FailPathContains = "/subscriptions.json";
        handler.DropReconciliation = true;
        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => service.Subscribe(user, plan.Handle, CancellationToken.None));
        Assert.IsTrue(ex.Status >= 500, $"status was {ex.Status}");
    }
}
