using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Errors;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.MaxioEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using M = MaxioAdvancedBilling.Models;

namespace PublicApiIntegrationTests.MaxioEndpoints;

[TestClass]
public class MaxioSettingsTests
{
    private static IConfiguration Config(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    [TestMethod]
    public void RefusesToLoadWithoutApiKey()
    {
        Assert.ThrowsException<InvalidOperationException>(() =>
            MaxioSettings.Load(Config(new() { ["Maxio:Subdomain"] = "site" })));
    }

    [TestMethod]
    public void RefusesToLoadWithoutSubdomainUnlessBaseUrlIsSet()
    {
        Assert.ThrowsException<InvalidOperationException>(() =>
            MaxioSettings.Load(Config(new() { ["Maxio:ApiKey"] = "k" })));
        var withBase = MaxioSettings.Load(Config(new() { ["Maxio:ApiKey"] = "k", ["Maxio:BaseUrl"] = "http://localhost:1234" }));
        Assert.AreEqual("http://localhost:1234", withBase.ToClientOptions().Server.Production.Us.BaseUrl);
    }

    [TestMethod]
    public void BaseUrlIsUsedVerbatimOtherwiseSubdomainIsUsed()
    {
        var derived = MaxioSettings.Load(Config(new() { ["Maxio:ApiKey"] = "k", ["Maxio:Subdomain"] = "mysite", ["Maxio:Environment"] = "Eu" })).ToClientOptions();
        Assert.AreEqual("mysite", derived.Server.Production.Eu.Site);
        Assert.AreEqual(MaxioAdvancedBilling.Servers.ServerEnvironment.Eu, derived.Environment);
        var overridden = MaxioSettings.Load(Config(new() { ["Maxio:ApiKey"] = "k", ["Maxio:Subdomain"] = "mysite", ["Maxio:BaseUrl"] = "https://example.test/base" })).ToClientOptions();
        Assert.AreEqual("https://example.test/base", overridden.Server.Production.Us.BaseUrl);
        Assert.AreEqual("https://example.test/base", overridden.Server.Production.Eu.BaseUrl);
    }
}

[TestClass]
public class MaxioClaimStoreTests
{
    [TestMethod]
    public async Task SecondClaimForTheSameKeyIsRefused()
    {
        var options = new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase("claims-" + Guid.NewGuid()).Options;
        await using var first = new CatalogContext(options);
        await using var second = new CatalogContext(options);

        var a = await new MaxioClaimStore(first).TryClaimAsync("subscribe:u:p", "ref:1", CancellationToken.None);
        var b = await new MaxioClaimStore(second).TryClaimAsync("subscribe:u:p", "ref:2", CancellationToken.None);

        Assert.IsNotNull(a);
        Assert.IsNull(b);
    }

    [TestMethod]
    public async Task OnlyOneCallerCanTakeOverAStaleClaim()
    {
        var options = new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase("claims-" + Guid.NewGuid()).Options;
        await using var db1 = new CatalogContext(options);
        var claim = await new MaxioClaimStore(db1).TryClaimAsync("k", "ref:1", CancellationToken.None);
        Assert.IsNotNull(claim);

        await using var db2 = new CatalogContext(options);
        await using var db3 = new CatalogContext(options);
        var winner = await new MaxioClaimStore(db2).TryTakeOverAsync(claim, "ref:2", CancellationToken.None);
        var loser = await new MaxioClaimStore(db3).TryTakeOverAsync(claim, "ref:3", CancellationToken.None);

        Assert.IsNotNull(winner);
        Assert.IsNull(loser);
    }
}

/// <summary>A dropped connection on a write is an unknown outcome: the gateway must settle it by re-reading.</summary>
[TestClass]
public class MaxioUnknownOutcomeTests
{
    private sealed class DroppingHandler : HttpMessageHandler
    {
        public int Sent;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sent++;
            throw new HttpRequestException("connection reset");
        }
    }

    private static (MaxioGateway Gateway, DroppingHandler Handler) Gateway()
    {
        var handler = new DroppingHandler();
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
        });
        return (new MaxioGateway(client, NullLogger<MaxioGateway>.Instance), handler);
    }

    private static Task<M.SubscriptionResponse> FailingCreate(MaxioGateway g, Func<CancellationToken, Task<M.SubscriptionResponse?>> reconcile) =>
        g.Write<M.SubscriptionResponse, CreateSubscriptionError>(
            c => g.Client.Subscriptions.CreateSubscription(new MaxioAdvancedBilling.Requests.Subscriptions.CreateSubscriptionOperationRequest
            {
                Body = new M.CreateSubscriptionRequest { Subscription = new M.CreateSubscription { ProductHandle = "p" } }
            }, cancellationToken: c),
            reconcile, CancellationToken.None);

    [TestMethod]
    public async Task ReconcilesWhenTheWriteLanded()
    {
        var (gateway, handler) = Gateway();
        var found = new M.SubscriptionResponse { Subscription = new M.Subscription { Id = 42 } };

        var result = await FailingCreate(gateway, _ => Task.FromResult<M.SubscriptionResponse?>(found));

        Assert.AreEqual(42, result.Subscription?.Id);
        Assert.AreEqual(1, handler.Sent, "a POST is never resent after a transport failure");
    }

    [TestMethod]
    public async Task ReportsAnUnknownOutcomeWhenTheReReadFindsNothing()
    {
        var (gateway, _) = Gateway();

        var ex = await Assert.ThrowsExceptionAsync<MaxioProblemException>(() =>
            FailingCreate(gateway, _ => Task.FromResult<M.SubscriptionResponse?>(null)));

        Assert.AreEqual(504, ex.Status);
    }
}
