#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Repositories.SubscriptionClaimTests;

public class SubscriptionClaimStoreTests
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(1);

    private readonly SubscriptionClaimStore _store = new(new DbContextOptionsBuilder<CatalogContext>()
        .UseInMemoryDatabase(databaseName: "SubscriptionClaims")
        .Options);

    private readonly string _reference = Guid.NewGuid().ToString("N");

    [Fact]
    public async Task OnlyOneOfSimultaneousCallersGetsTheClaim()
    {
        var claims = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => Task.Run(() => Acquire(Lifetime))));

        Assert.Single(claims, c => c is not null);
    }

    [Fact]
    public async Task ReleasingFreesTheClaim()
    {
        var claim = await Acquire(Lifetime);

        await _store.ReleaseAsync(claim!, CancellationToken.None);

        Assert.NotNull(await Acquire(Lifetime));
    }

    [Fact]
    public async Task AnExpiredClaimCanBeTakenOverAndItsOldHolderCannotReleaseIt()
    {
        var abandoned = await Acquire(TimeSpan.FromSeconds(-1));
        var current = await Acquire(Lifetime);
        Assert.NotNull(current);

        await _store.ReleaseAsync(abandoned!, CancellationToken.None);

        Assert.Null(await Acquire(Lifetime));
    }

    private Task<ApplicationCore.Entities.SubscriptionAggregate.SubscriptionClaim?> Acquire(TimeSpan lifetime) =>
        _store.TryAcquireAsync(_reference, lifetime, CancellationToken.None);
}
