using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioBillingInfrastructureTest
{
    private static Dictionary<string, string?> ValidSettings() => new()
    {
        ["Maxio:ApiKey"] = "placeholder",
        ["Maxio:Subdomain"] = "example-site",
        ["Maxio:ProductFamilyHandle"] = "family",
    };

    private static IHost BuildHost(Dictionary<string, string?> settings) =>
        Host.CreateDefaultBuilder()
            .ConfigureAppConfiguration(c => { c.Sources.Clear(); c.AddInMemoryCollection(settings); })
            .ConfigureServices((ctx, services) => services.AddMaxioSubscriptionBilling(ctx.Configuration))
            .Build();

    [DataTestMethod]
    [DataRow("Maxio:ApiKey")]
    [DataRow("Maxio:ProductFamilyHandle")]
    [DataRow("Maxio:Subdomain")]
    public async Task HostRefusesToStartWhenARequiredSettingIsBlank(string key)
    {
        var settings = ValidSettings();
        settings[key] = "  ";
        using var host = BuildHost(settings);

        var ex = await Assert.ThrowsExceptionAsync<OptionsValidationException>(() => host.StartAsync());
        StringAssert.Contains(ex.Message, key);
        Assert.IsFalse(ex.Message.Contains("placeholder"), "validation messages must never echo a value");
    }

    [TestMethod]
    public async Task BaseUrlAloneSatisfiesTheHostRequirement()
    {
        var settings = ValidSettings();
        settings["Maxio:Subdomain"] = null;
        settings["Maxio:BaseUrl"] = "https://billing-proxy.example";
        using var host = BuildHost(settings);

        await host.StartAsync();
        await host.StopAsync();
    }

    [TestMethod]
    public void BaseUrlOverrideIsUsedVerbatimOnTheSelectedEnvironment()
    {
        var options = MaxioBillingServiceCollectionExtensions.BuildClientOptions(
            new MaxioSettings { ApiKey = "k", Subdomain = "ignored", ProductFamilyHandle = "f", BaseUrl = "https://billing-proxy.example/maxio" },
            NullLoggerFactory.Instance, TimeProvider.System);

        Assert.AreEqual(MaxioAdvancedBilling.Servers.ServerEnvironment.Us, options.Environment);
        Assert.AreEqual("https://billing-proxy.example/maxio", options.Server.Production.Us.BaseUrl);
        Assert.AreEqual("k", options.BasicAuth!.Username);
        Assert.AreEqual("x", options.BasicAuth.Password);
        Assert.IsFalse(options.Logging.LogRequestBody);
    }

    [TestMethod]
    public void SubdomainFillsTheSiteVariableWhenNoBaseUrl()
    {
        var options = MaxioBillingServiceCollectionExtensions.BuildClientOptions(
            new MaxioSettings { ApiKey = "k", Subdomain = "my-site", ProductFamilyHandle = "f" },
            NullLoggerFactory.Instance, TimeProvider.System);

        Assert.AreEqual("my-site", options.Server.Production.Us.Site);
        Assert.AreEqual("https://{site}.chargify.com", options.Server.Production.Us.BaseUrl);
    }

    [TestMethod]
    public void CustomerReferenceIsStableCaseInsensitiveAndFreeOfPersonalData()
    {
        var a = BillingShopperResolver.CustomerReferenceFor("demouser@microsoft.com");
        var b = BillingShopperResolver.CustomerReferenceFor("DemoUser@Microsoft.com ");

        Assert.AreEqual(a, b);
        Assert.IsFalse(a.Contains("demouser"));
        StringAssert.StartsWith(a, "eshop-");
    }

    [TestMethod]
    public void NamesAreDerivedFromTheEmail()
    {
        Assert.AreEqual(("Jane", "Doe"), MaxioSubscriptionBillingService.NamesFromEmail("jane.doe@example.com"));
        Assert.AreEqual(("Demouser", "Shopper"), MaxioSubscriptionBillingService.NamesFromEmail("demouser@microsoft.com"));
    }

    [TestMethod]
    public async Task ConvergeReturnsWhatTheProviderHoldsAfterAnAmbiguousWrite()
    {
        var gate = new ConvergeGate();
        string? stored = null;

        var result = await gate.OnceAsync<string>("k",
            find: _ => Task.FromResult(stored),
            write: _ =>
            {
                stored = "landed";
                throw new SubscriptionBillingException(BillingFailureKind.Timeout, "timed out");
            },
            CancellationToken.None);

        Assert.AreEqual("landed", result);
        Assert.AreEqual(0, gate.ActiveKeys, "no turn may outlive the request");
    }

    [TestMethod]
    public async Task ConvergeRethrowsARealRefusalAndKeepsNothingBehind()
    {
        var gate = new ConvergeGate();

        await Assert.ThrowsExceptionAsync<SubscriptionBillingException>(() => gate.OnceAsync<string>("k",
            find: _ => Task.FromResult<string?>(null),
            write: _ => throw new SubscriptionBillingException(BillingFailureKind.Rejected, "no", 422),
            CancellationToken.None));

        Assert.AreEqual(0, gate.ActiveKeys);
    }

    [TestMethod]
    public async Task ConvergeSerialisesCallersOfOneKey()
    {
        var gate = new ConvergeGate();
        var writes = 0;
        string? stored = null;

        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => gate.OnceAsync<string>("k",
            find: _ => Task.FromResult(stored),
            write: async _ =>
            {
                Interlocked.Increment(ref writes);
                await Task.Delay(20);
                return stored = "one";
            },
            CancellationToken.None)));

        Assert.AreEqual(1, writes);
        Assert.IsTrue(results.All(r => r == "one"));
        Assert.AreEqual(0, gate.ActiveKeys);
    }
}
