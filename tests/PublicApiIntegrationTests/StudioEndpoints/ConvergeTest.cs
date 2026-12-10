using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.StudioEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi.Core.Exceptions;

namespace PublicApiIntegrationTests.StudioEndpoints;

[TestClass]
public class ConvergeTest
{
    private sealed record Booking(int N);

    private static SdkConnectionException Dropped() =>
        new("dropped") { Method = System.Net.Http.HttpMethod.Post, RequestUri = new Uri("https://studio.invalid/write") };

    [TestMethod]
    public async Task ManyCallersOfOneKeyWriteOnceAndAllGetTheSuccess()
    {
        var converge = new Converge();
        Booking? held = null;
        var writes = 0;

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => converge.Once<Booking>("k",
            _ => Task.FromResult(held),
            async _ =>
            {
                await Task.Delay(20);
                Interlocked.Increment(ref writes);
                return held = new Booking(writes);
            }, CancellationToken.None)));

        Assert.AreEqual(1, writes);
        Assert.IsTrue(results.All(r => r.N == 1));
    }

    [TestMethod]
    public async Task ADroppedWriteThatLandedIsTheSuccess()
    {
        var converge = new Converge();
        Booking? held = null;

        var result = await converge.Once<Booking>("k",
            _ => Task.FromResult(held),
            _ =>
            {
                held = new Booking(7); // the provider acted, then the connection died
                throw Dropped();
            }, CancellationToken.None);

        Assert.AreEqual(7, result.N);
    }

    [TestMethod]
    public async Task ARealRefusalStandsWhenNothingHoldsTheKey()
    {
        var converge = new Converge();

        await Assert.ThrowsExceptionAsync<StudioException>(() => converge.Once<Booking>("k",
            _ => Task.FromResult<Booking?>(null),
            _ => throw StudioException.Conflict("That class is full."), CancellationToken.None));
    }

    [TestMethod]
    public async Task NothingIsLeftBehindAfterAFailure()
    {
        var converge = new Converge();
        var attempts = 0;

        for (var i = 0; i < 2; i++)
        {
            try
            {
                await converge.Once<Booking>("k", _ => Task.FromResult<Booking?>(null),
                    _ => { attempts++; throw Dropped(); }, CancellationToken.None);
            }
            catch (SdkConnectionException)
            {
            }
        }

        Assert.AreEqual(2, attempts, "a failed attempt leaves no marker that turns the next one away");
    }
}
