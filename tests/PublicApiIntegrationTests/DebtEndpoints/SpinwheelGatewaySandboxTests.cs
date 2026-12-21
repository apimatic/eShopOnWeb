using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.DebtManager;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.DebtEndpoints;

/// <summary>
/// How the gateway translates Spinwheel's real answers, against the sandbox (no stubs).
/// </summary>
[TestClass]
public class SpinwheelGatewaySandboxTests
{
    private static SpinwheelGateway Gateway => ProgramTest.Services.GetRequiredService<SpinwheelGateway>();

    [TestMethod]
    public async Task ReadsALinkedUsersProfile()
    {
        var userId = await SpinwheelSandbox.UserIdAsync();
        var profile = await Gateway.GetUserAsync(userId, CancellationToken.None);
        Assert.AreEqual(userId, profile.UserId);
        Assert.AreEqual(0, DebtMapper.ToDebts(profile).Count);
    }

    [TestMethod]
    public async Task UnknownUserIsNotFound()
    {
        SpinwheelSandbox.RequireKey();
        var failure = await Assert.ThrowsExceptionAsync<SpinwheelFailure>(
            () => Gateway.GetUserAsync(Guid.NewGuid().ToString(), CancellationToken.None));
        Assert.AreEqual(SpinwheelFailureKind.NotFound, failure.Kind);
        Assert.AreEqual(404, failure.ProviderStatus);
    }

    [TestMethod]
    public async Task UnknownRefreshIsNotFound()
    {
        var userId = await SpinwheelSandbox.UserIdAsync();
        var failure = await Assert.ThrowsExceptionAsync<SpinwheelFailure>(
            () => Gateway.GetRefreshStatusAsync(userId, Guid.NewGuid().ToString(), CancellationToken.None));
        Assert.AreEqual(SpinwheelFailureKind.NotFound, failure.Kind);
    }

    [TestMethod]
    // Spinwheel answers 404 for an unknown card, or 403 when the key may not use the secure host
    // (the case for the sandbox key this was built against); either way a 4xx with a reason.
    public async Task UpdatingACardSpinwheelDoesNotKnowIsRefusedWithAReason()
    {
        var userId = await SpinwheelSandbox.UserIdAsync();
        var failure = await Assert.ThrowsExceptionAsync<SpinwheelFailure>(
            () => Gateway.UpdateCreditCardAsync(userId, Guid.NewGuid().ToString(), "123456789", null));
        Console.WriteLine($"{failure.Kind} {failure.ProviderStatus} {failure.ProviderCode}: {failure.Reason}");
        Assert.IsTrue(failure.ProviderStatus is >= 400 and < 500, $"status {failure.ProviderStatus}");
        Assert.IsFalse(string.IsNullOrWhiteSpace(failure.Reason));
    }

    [TestMethod]
    public async Task RefreshingACardSpinwheelDoesNotKnowIsRefusedWithAReason()
    {
        var userId = await SpinwheelSandbox.UserIdAsync();
        var failure = await Assert.ThrowsExceptionAsync<SpinwheelFailure>(
            () => Gateway.RequestBalanceRefreshAsync(userId, Guid.NewGuid().ToString(), new[] { Guid.NewGuid().ToString() }));
        Console.WriteLine($"{failure.Kind} {failure.ProviderStatus} {failure.ProviderCode}: {failure.Reason}");
        Assert.IsTrue(failure.ProviderStatus is >= 400 and < 500, $"status {failure.ProviderStatus}");
        Assert.IsFalse(string.IsNullOrWhiteSpace(failure.Reason));
    }
}
