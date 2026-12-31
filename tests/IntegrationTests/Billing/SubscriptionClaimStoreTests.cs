using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Billing;

public class SubscriptionClaimStoreTests
{
    private sealed class SettableClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly SettableClock _clock = new();
    private readonly ISubscriptionClaimStore _store;

    public SubscriptionClaimStoreTests()
    {
        var databaseName = Guid.NewGuid().ToString();
        var services = new ServiceCollection()
            .AddDbContext<CatalogContext>(options => options.UseInMemoryDatabase(databaseName))
            .BuildServiceProvider();
        _store = new SubscriptionClaimStore(services.GetRequiredService<IServiceScopeFactory>(), _clock);
    }

    [Fact]
    public async Task GrantsOneOfManyConcurrentClaims()
    {
        var attempts = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => _store.TryClaimAsync("a", default))));

        Assert.Single(attempts, attempt => attempt is not null);
    }

    [Fact]
    public async Task GrantsOneOfManyConcurrentTakeovers()
    {
        await _store.CompleteAsync(await _store.TryClaimAsync("a", default), 1, 2, "ref");

        var attempts = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => _store.TryClaimAsync("a", default))));

        var winner = Assert.Single(attempts, attempt => attempt is not null);
        Assert.Equal("ref", winner.PreviousReference);
        Assert.Null(winner.OutcomeUnknownSince);
    }

    [Fact]
    public async Task ReleasedClaimCanBeTakenAgain()
    {
        await _store.ReleaseAsync(await _store.TryClaimAsync("a", default));

        Assert.NotNull(await _store.TryClaimAsync("a", default));
    }

    [Fact]
    public async Task ExpiredClaimIsTakenOverAsUnknownAndItsHolderIsShutOut()
    {
        var abandoned = await _store.TryClaimAsync("a", default);
        await _store.RecordReferenceAsync(abandoned, "sent", default);
        var claimedAt = _clock.Now;
        _clock.Now += SubscriptionService.ClaimLease;

        var successor = await _store.TryClaimAsync("a", default);

        Assert.Equal("sent", successor.PreviousReference);
        Assert.Equal(claimedAt, successor.OutcomeUnknownSince);
        Assert.False(await _store.RecordReferenceAsync(abandoned, "late", default));
        await _store.ReleaseAsync(abandoned);
        Assert.Null(await _store.TryClaimAsync("a", default));
    }

    [Fact]
    public async Task UnknownOutcomeIsHandedToTheNextHolder()
    {
        var since = _clock.Now.AddSeconds(-10);
        await _store.MarkOutcomeUnknownAsync(await _store.TryClaimAsync("a", default), since);

        Assert.Equal(since, (await _store.TryClaimAsync("a", default)).OutcomeUnknownSince);
    }
}
