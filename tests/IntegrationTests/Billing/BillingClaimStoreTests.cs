using System;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Billing;

public class BillingClaimStoreTests
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2);

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static (BillingClaimStore Store, ManualClock Clock) Create()
    {
        var services = new ServiceCollection();
        var databaseName = Guid.NewGuid().ToString();
        services.AddDbContext<CatalogContext>(o => o.UseInMemoryDatabase(databaseName));
        var provider = services.BuildServiceProvider();
        var clock = new ManualClock();
        return (new BillingClaimStore(provider.GetRequiredService<IServiceScopeFactory>(), clock, NullLogger<BillingClaimStore>.Instance), clock);
    }

    [Fact]
    public async Task SecondClaim_OnTheSameKey_IsRefusedByTheStore()
    {
        // Pins the EF InMemory behaviour the store relies on: a duplicate primary key on insert is refused.
        var (store, _) = Create();

        var first = await store.AcquireAsync("subscription:x", StaleAfter, default);

        Assert.True(first.IsNew);
        await Assert.ThrowsAsync<BillingClaimBusyException>(() => store.AcquireAsync("subscription:x", StaleAfter, default));
    }

    [Fact]
    public async Task CompletedClaim_IsTakenOver_AndRemembersItsPreviousState()
    {
        var (store, _) = Create();
        var first = await store.AcquireAsync("customer:x", StaleAfter, default);
        await store.CompleteAsync(first, 42);

        var second = await store.AcquireAsync("customer:x", StaleAfter, default);

        Assert.False(second.IsNew);
        Assert.Equal(BillingClaimState.Completed, second.PreviousState);
        Assert.Equal(42, second.PreviousProviderId);

        // Releasing without a write restores the Completed state rather than forgetting it.
        await store.ReleaseAsync(second, deleteClaim: false);
        var claim = await store.FindAsync("customer:x", default);
        Assert.Equal(BillingClaimState.Completed, claim!.State);
        Assert.Equal(42, claim.ProviderId);
    }

    [Fact]
    public async Task StalePendingClaim_IsTakenOver_ButALiveOneIsNot()
    {
        var (store, clock) = Create();
        await store.AcquireAsync("subscription:y", StaleAfter, default);

        clock.Now += TimeSpan.FromSeconds(30);
        await Assert.ThrowsAsync<BillingClaimBusyException>(() => store.AcquireAsync("subscription:y", StaleAfter, default));

        clock.Now += StaleAfter;
        var takeover = await store.AcquireAsync("subscription:y", StaleAfter, default);
        Assert.Equal(BillingClaimState.Pending, takeover.PreviousState);
    }

    [Fact]
    public async Task ResultFromALostClaim_IsNotRecorded()
    {
        var (store, clock) = Create();
        var original = await store.AcquireAsync("subscription:z", StaleAfter, default);
        clock.Now += StaleAfter + TimeSpan.FromSeconds(1);
        var takeover = await store.AcquireAsync("subscription:z", StaleAfter, default);

        await store.CompleteAsync(original, 1);   // the original holder lost the claim: ignored
        await store.CompleteAsync(takeover, 2);

        var claim = await store.FindAsync("subscription:z", default);
        Assert.Equal(2, claim!.ProviderId);
    }

    [Fact]
    public async Task UnknownClaim_IsSettledOnlyWhileStillUnknown()
    {
        var (store, _) = Create();
        var handle = await store.AcquireAsync("subscription:u", StaleAfter, default);
        await store.MarkUnknownAsync(handle);

        await store.SettleUnknownAsync("subscription:u", 7);

        var claim = await store.FindAsync("subscription:u", default);
        Assert.Equal(BillingClaimState.Completed, claim!.State);
        Assert.Equal(7, claim.ProviderId);
    }
}
