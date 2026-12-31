using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Repositories.SubscriptionClaimStoreTests;

public class TryAcquire
{
    private readonly SubscriptionClaimStore _store;
    private readonly string _reference = $"eshop-user-{Guid.NewGuid():N}";

    public TryAcquire()
    {
        var database = Guid.NewGuid().ToString();
        var services = new ServiceCollection()
            .AddDbContext<CatalogContext>(options => options.UseInMemoryDatabase(database))
            .BuildServiceProvider();
        _store = new SubscriptionClaimStore(services.GetRequiredService<IServiceScopeFactory>());
    }

    [Fact]
    public async Task LetsOnlyOneOfManyConcurrentCallersIn()
    {
        var attempts = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => Task.Run(() => _store.TryAcquireAsync(Claim(), CancellationToken.None))));

        Assert.Single(attempts, a => a.Acquired);
    }

    [Fact]
    public async Task CanBeTakenAgainOnceReleased()
    {
        var first = await _store.TryAcquireAsync(Claim(), CancellationToken.None);
        await _store.ReleaseAsync(first.Claim, CancellationToken.None);

        Assert.True((await _store.TryAcquireAsync(Claim(), CancellationToken.None)).Acquired);
    }

    [Fact]
    public async Task TakesOverAnExpiredClaimAndItsOldHolderCannotReleaseIt()
    {
        var abandoned = await _store.TryAcquireAsync(Claim(DateTimeOffset.UtcNow.AddMinutes(-1)), CancellationToken.None);
        var takeover = await _store.TryAcquireAsync(Claim(), CancellationToken.None);

        await _store.ReleaseAsync(abandoned.Claim, CancellationToken.None);
        var third = await _store.TryAcquireAsync(Claim(), CancellationToken.None);

        Assert.True(takeover.Acquired);
        Assert.False(third.Acquired);
    }

    [Fact]
    public async Task KeepsAnUnconfirmedSubscriptionClaimUntilItExpires()
    {
        var first = await _store.TryAcquireAsync(Claim(), CancellationToken.None);
        first.Claim.MarkUnconfirmed(SubscriptionClaimStatus.SubscriptionUnconfirmed);
        await _store.UpdateAsync(first.Claim, CancellationToken.None);

        var second = await _store.TryAcquireAsync(Claim(), CancellationToken.None);

        Assert.False(second.Acquired);
        Assert.Equal(SubscriptionClaimStatus.SubscriptionUnconfirmed, second.Claim.Status);
    }

    private SubscriptionClaim Claim(DateTimeOffset? expiresAt = null) =>
        new(_reference, "pro", $"eshop-sub-{Guid.NewGuid():N}", expiresAt ?? DateTimeOffset.UtcNow.AddMinutes(2));
}
