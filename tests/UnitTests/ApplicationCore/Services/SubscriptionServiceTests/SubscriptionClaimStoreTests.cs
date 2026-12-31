using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class SubscriptionClaimStoreTests
{
    private const string Reference = "eshop:shopper@example.com";
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;

    private readonly SubscriptionClaimStore _store = new(new DbContextOptionsBuilder<CatalogContext>()
        .UseInMemoryDatabase($"claims-{Guid.NewGuid()}")
        .Options);

    private SubscriptionClaim NewClaim() => new(Reference, "pro", _now);

    [Fact]
    public async Task LetsOnlyOneOfManyConcurrentCallersClaim()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => Task.Run(() => _store.TryAddAsync(NewClaim()))));

        Assert.Single(results, claimed => claimed);
    }

    [Fact]
    public async Task CanBeClaimedAgainAfterRelease()
    {
        var claim = NewClaim();
        await _store.TryAddAsync(claim);

        await _store.ReleaseAsync(claim);

        Assert.True(await _store.TryAddAsync(NewClaim()));
    }

    [Fact]
    public async Task LetsOnlyOneCallerTakeOver()
    {
        await _store.TryAddAsync(NewClaim());
        var first = await _store.FindAsync(Reference);
        var second = await _store.FindAsync(Reference);

        Assert.True(await _store.TryTakeOverAsync(first!, "pro", _now));
        Assert.False(await _store.TryTakeOverAsync(second!, "pro", _now));
    }

    [Fact]
    public async Task StopsASupersededHolderFromChangingTheClaim()
    {
        var original = NewClaim();
        await _store.TryAddAsync(original);
        var successor = await _store.FindAsync(Reference);
        await _store.TryTakeOverAsync(successor!, "basic", _now);

        original.MarkOutcomeUnknown(_now);
        Assert.False(await _store.TryUpdateAsync(original));
        await _store.ReleaseAsync(original);

        var current = await _store.FindAsync(Reference);
        Assert.Equal("basic", current?.PlanHandle);
        Assert.Equal(SubscriptionClaimStatus.InProgress, current?.Status);
    }
}
