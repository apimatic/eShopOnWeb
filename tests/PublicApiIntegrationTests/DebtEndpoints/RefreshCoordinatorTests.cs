using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Spinwheel;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.DebtEndpoints;

[TestClass]
public class RefreshCoordinatorTests
{
    [TestMethod]
    public async Task SecondAcquire_ResumesSameRefresh_WithoutStartingAnother()
    {
        var coordinator = new RefreshCoordinator();
        var starts = 0;

        Task<SpinwheelResult<bool>> Starter(string _)
        {
            Interlocked.Increment(ref starts);
            return Task.FromResult(SpinwheelResult<bool>.Ok(true));
        }

        var first = await coordinator.AcquireAsync("shopper", Starter, CancellationToken.None);
        var second = await coordinator.AcquireAsync("shopper", Starter, CancellationToken.None);

        Assert.IsTrue(first.IsSuccess);
        Assert.IsTrue(second.IsSuccess);
        Assert.AreEqual(first.Value, second.Value);
        Assert.AreEqual(1, starts, "A retry must resume the in-flight refresh, not start a new one.");
    }

    [TestMethod]
    public async Task AfterComplete_NextAcquire_StartsNewRefresh()
    {
        var coordinator = new RefreshCoordinator();
        var starts = 0;
        Task<SpinwheelResult<bool>> Starter(string _)
        {
            Interlocked.Increment(ref starts);
            return Task.FromResult(SpinwheelResult<bool>.Ok(true));
        }

        var first = await coordinator.AcquireAsync("shopper", Starter, CancellationToken.None);
        coordinator.Complete("shopper");
        var second = await coordinator.AcquireAsync("shopper", Starter, CancellationToken.None);

        Assert.AreEqual(2, starts);
        Assert.AreNotEqual(first.Value, second.Value);
    }

    [TestMethod]
    public async Task FailedStart_IsNotRetainedAsActive()
    {
        var coordinator = new RefreshCoordinator();
        var starts = 0;
        Task<SpinwheelResult<bool>> FailingStarter(string _)
        {
            Interlocked.Increment(ref starts);
            return Task.FromResult(SpinwheelResult<bool>.Fail(400, "bad"));
        }

        var first = await coordinator.AcquireAsync("shopper", FailingStarter, CancellationToken.None);
        var second = await coordinator.AcquireAsync("shopper", FailingStarter, CancellationToken.None);

        Assert.IsFalse(first.IsSuccess);
        Assert.IsFalse(second.IsSuccess);
        // A failed start leaves no active refresh, so the next attempt tries again.
        Assert.AreEqual(2, starts);
    }

    [TestMethod]
    public async Task DifferentShoppers_AreIndependent()
    {
        var coordinator = new RefreshCoordinator();
        Task<SpinwheelResult<bool>> Starter(string id) => Task.FromResult(SpinwheelResult<bool>.Ok(true));

        var a = await coordinator.AcquireAsync("a", Starter, CancellationToken.None);
        var b = await coordinator.AcquireAsync("b", Starter, CancellationToken.None);

        Assert.AreNotEqual(a.Value, b.Value);
    }
}
