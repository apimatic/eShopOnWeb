using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("POST", "api/subscriptions/1/switch")]
    [DataRow("POST", "api/subscriptions/1/cancel")]
    public async Task RequireAJwt(string method, string route)
    {
        var response = await ProgramTest.NewClient.SendAsync(new HttpRequestMessage(new HttpMethod(method), route));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ConvergeWritesOnceWhenNothingIsHeld()
    {
        var converge = new Converge();
        var writes = 0;
        var result = await converge.Once<string>("k", _ => Task.FromResult<string?>(null),
            _ => Task.FromResult("created" + ++writes), CancellationToken.None);
        Assert.AreEqual("created1", result);
    }

    [TestMethod]
    public async Task ConvergeAnswersFromWhatIsHeldWithoutWriting()
    {
        var converge = new Converge();
        var result = await converge.Once<string>("k", _ => Task.FromResult<string?>("held"),
            _ => throw new InvalidOperationException("must not write"), CancellationToken.None);
        Assert.AreEqual("held", result);
    }

    [TestMethod]
    public async Task ConvergeSettlesADroppedWriteByFindingWhatLanded()
    {
        var converge = new Converge();
        var landed = false;
        var result = await converge.Once<string>("k",
            _ => Task.FromResult(landed ? "landed" : null),
            _ =>
            {
                landed = true; // the provider acted, then the connection died
                throw new SdkConnectionException("dropped") { Method = HttpMethod.Post, RequestUri = new Uri("https://example.test/x") };
            }, CancellationToken.None);
        Assert.AreEqual("landed", result);
    }

    [TestMethod]
    public async Task ConvergeRunsConcurrentCallersOfOneKeyInTurn()
    {
        var converge = new Converge();
        var held = (string?)null;
        var writes = 0;
        Task<string> Call() => converge.Once<string>("same", _ => Task.FromResult(held),
            async _ => { await Task.Delay(50); Interlocked.Increment(ref writes); held = "x"; return "x"; },
            CancellationToken.None);
        var all = await Task.WhenAll(Call(), Call(), Call());
        Assert.AreEqual(1, writes);
        CollectionAssert.AreEqual(new[] { "x", "x", "x" }, all);
    }
}
