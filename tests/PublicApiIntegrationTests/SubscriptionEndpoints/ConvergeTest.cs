using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class ConvergeTest
{
    private sealed class Record { }

    [TestMethod]
    public async Task ConcurrentCallersOfOneKeyWriteOnceAndAllGetTheSuccess()
    {
        var converge = new Converge();
        Record? store = null;
        var writes = 0;

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => converge.Once("k",
            _ => Task.FromResult(store),
            async _ =>
            {
                Interlocked.Increment(ref writes);
                await Task.Delay(20);
                return store = new Record();
            }, CancellationToken.None)));

        Assert.AreEqual(1, writes);
        Assert.IsTrue(results.All(r => ReferenceEquals(r, store)));
    }

    [TestMethod]
    public async Task DroppedWriteThatLandedIsReportedAsSuccess()
    {
        var converge = new Converge();
        Record? store = null;

        var result = await converge.Once("k",
            _ => Task.FromResult(store),
            _ =>
            {
                store = new Record(); // the provider acted ...
                throw new MaxioAdvancedBilling.Core.Exceptions.SdkConnectionException("dropped")
                {
                    Method = HttpMethod.Post,
                    RequestUri = new Uri("https://example.test/x")
                }; // ... but the connection died
            }, CancellationToken.None);

        Assert.AreSame(store, result);
    }

    [TestMethod]
    public async Task FailureStandsWhenNothingHoldsTheKey()
    {
        var converge = new Converge();
        await Assert.ThrowsExceptionAsync<MaxioAdvancedBilling.Core.Exceptions.SdkConnectionException>(() =>
            converge.Once<Record>("k",
                _ => Task.FromResult<Record?>(null),
                _ => throw new MaxioAdvancedBilling.Core.Exceptions.SdkConnectionException("down")
                {
                    Method = HttpMethod.Post,
                    RequestUri = new Uri("https://example.test/x")
                }, CancellationToken.None));
    }

    [TestMethod]
    public async Task SubscriptionEndpointsRequireAuthentication()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        response = await ProgramTest.NewClient.GetAsync("api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
