using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private static SdkConnectionException Dropped(string msg) =>
        new(msg) { Method = HttpMethod.Post, RequestUri = new Uri("https://example.test/x") };

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresJwt(string method, string route)
    {
        var response = await ProgramTest.NewClient.SendAsync(new HttpRequestMessage(new HttpMethod(method), route));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task Converge_ConcurrentCallersWriteOnce()
    {
        var converge = new Converge();
        string? record = null;
        var writes = 0;

        Task<string?> Find(CancellationToken _) => Task.FromResult(record);
        async Task<string> Write(CancellationToken _)
        {
            Interlocked.Increment(ref writes);
            await Task.Delay(50);
            record = "done";
            return "done";
        }

        var results = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(_ => converge.Once("k", Find, Write, CancellationToken.None)));

        Assert.AreEqual(1, writes);
        Assert.IsTrue(results.All(r => r == "done"));
    }

    [TestMethod]
    public async Task Converge_DroppedWriteThatLandedIsTheSuccess()
    {
        var converge = new Converge();
        var landed = false;

        var result = await converge.Once<string>("k2",
            _ => Task.FromResult(landed ? "held" : null),
            _ =>
            {
                landed = true; // the provider acted, then the connection died
                throw Dropped("dropped");
            },
            CancellationToken.None);

        Assert.AreEqual("held", result);
    }

    [TestMethod]
    public async Task Converge_RealRefusalStands()
    {
        var converge = new Converge();
        await Assert.ThrowsExceptionAsync<SdkConnectionException>(() => converge.Once<string>("k3",
            _ => Task.FromResult<string?>(null),
            _ => throw Dropped("down"),
            CancellationToken.None));
    }
}
