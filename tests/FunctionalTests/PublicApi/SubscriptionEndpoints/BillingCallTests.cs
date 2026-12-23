using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Xunit;

namespace Microsoft.eShopWeb.FunctionalTests.PublicApi.SubscriptionEndpoints;

public class BillingCallTests
{
    [Fact]
    public async Task ReturnsTheResultOfAnOperationThatFinishesInTime()
    {
        var result = await BillingCall.WithDeadlineAsync(TimeSpan.FromSeconds(30), CancellationToken.None, _ => Task.FromResult(42));

        Assert.Equal(42, result);
    }

    [Fact]
    public async Task AnOperationThatOverrunsItsDeadlineIsReportedAsBillingUnavailable()
    {
        await Assert.ThrowsAsync<BillingUnavailableException>(() =>
            BillingCall.WithDeadlineAsync<int>(TimeSpan.FromMilliseconds(30), CancellationToken.None, async deadline =>
            {
                await Task.Delay(Timeout.Infinite, deadline);
                return 0;
            }));
    }

    [Fact]
    public async Task ACallerThatGoesAwayIsNotReportedAsABillingOutage()
    {
        using var requestAborted = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            BillingCall.WithDeadlineAsync<int>(TimeSpan.FromSeconds(30), requestAborted.Token, async deadline =>
            {
                await Task.Delay(Timeout.Infinite, deadline);
                return 0;
            }));
    }
}
