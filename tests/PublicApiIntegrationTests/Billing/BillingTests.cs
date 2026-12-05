using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Billing;

[TestClass]
public class BillingTests
{
    private static MaxioCaller Caller() => new(NullLogger<MaxioCaller>.Instance);

    [TestMethod]
    public async Task UnknownWriteOutcome_IsSettledByReRead_WhenTheWriteLanded()
    {
        var result = await Caller().WriteAsync("test",
            _ => Task.FromException<string>(new BillingException(503, "connection failed", outcomeUnknown: true)),
            _ => Task.FromResult<string?>("landed"),
            CancellationToken.None);
        Assert.AreEqual("landed", result);
    }

    [TestMethod]
    public async Task UnknownWriteOutcome_IsReportedAsNotApplied_WhenReReadFindsNothing()
    {
        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => Caller().WriteAsync("test",
            _ => Task.FromException<string>(new BillingException(503, "connection failed", outcomeUnknown: true)),
            _ => Task.FromResult<string?>(null),
            CancellationToken.None));
        Assert.AreEqual(503, ex.StatusCode);
    }

    [TestMethod]
    public void MissingMaxioSettings_RefuseToStart()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:Subdomain"] = "x",
            ["Maxio:Environment"] = "US"
        }).Build();
        var ex = Assert.ThrowsException<InvalidOperationException>(() => new ServiceCollection().AddMaxioBilling(config));
        StringAssert.Contains(ex.Message, "Maxio:ApiKey");
    }
}
