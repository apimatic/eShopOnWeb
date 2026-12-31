using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Repositories.BillingClaimStoreTests;

public class ClaimDuplicates
{
    private readonly EfBillingClaimStore _store;

    public ClaimDuplicates()
    {
        var database = Guid.NewGuid().ToString();
        var provider = new ServiceCollection()
            .AddDbContext<CatalogContext>(o => o.UseInMemoryDatabase(database))
            .BuildServiceProvider();
        _store = new EfBillingClaimStore(provider.GetRequiredService<IServiceScopeFactory>());
    }

    private static BillingClaim NewClaim() =>
        BillingClaim.ForSubscription("shopper@example.com", "eshop-pro", DateTimeOffset.UtcNow);

    [Fact]
    public async Task OnlyOneOfManyConcurrentCallersGetsAClaim()
    {
        for (var round = 0; round < 25; round++)
        {
            var claims = Enumerable.Range(0, 8).Select(_ => NewClaim()).ToArray();

            var results = await Task.WhenAll(claims.Select(c => Task.Run(() => _store.TryAcquireAsync(c))));

            Assert.Single(results, acquired => acquired);
            var winner = claims[Array.IndexOf(results, true)];
            await _store.ReleaseAsync(winner.Key, winner.AttemptReference);
        }
    }

    [Fact]
    public async Task AStaleHolderCannotReleaseOrCompleteANewerAttempt()
    {
        var earlier = NewClaim();
        await _store.TryAcquireAsync(earlier);
        await _store.ReleaseAsync(earlier.Key, earlier.AttemptReference);
        var newer = NewClaim();
        await _store.TryAcquireAsync(newer);

        await _store.CompleteAsync(earlier.Key, earlier.AttemptReference, 1);
        await _store.ReleaseAsync(earlier.Key, earlier.AttemptReference);

        var held = await _store.GetAsync(newer.Key);
        Assert.NotNull(held);
        Assert.Equal(newer.AttemptReference, held!.AttemptReference);
        Assert.Equal(BillingClaimStatus.Pending, held.Status);
    }

    [Fact]
    public async Task ACompletedClaimKeepsTheSubscriptionId()
    {
        var claim = NewClaim();
        await _store.TryAcquireAsync(claim);

        await _store.CompleteAsync(claim.Key, claim.AttemptReference, 42);

        var held = await _store.GetAsync(claim.Key);
        Assert.Equal(BillingClaimStatus.Completed, held!.Status);
        Assert.Equal(42, held.SubscriptionId);
        Assert.False(await _store.TryAcquireAsync(NewClaim()));
    }
}
