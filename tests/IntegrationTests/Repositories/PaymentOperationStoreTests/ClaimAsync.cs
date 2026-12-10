using System;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Repositories.PaymentOperationStoreTests;

/// <summary>
/// Pins the duplicate-claim refusal on the store the app actually runs against (EF in-memory): a second
/// claim for the same key, from a different DbContext (a different request), must be refused by the store.
/// </summary>
public class ClaimAsync
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly DbContextOptions<CatalogContext> _options = new DbContextOptionsBuilder<CatalogContext>()
        .UseInMemoryDatabase(databaseName: "claims-" + Guid.NewGuid())
        .Options;

    private readonly Clock _clock = new();

    private EfPaymentOperationStore NewStore() => new(new CatalogContext(_options), _clock);

    private PaymentOperation Candidate(string key) => new(key, "pay", Guid.NewGuid().ToString("N"), null, _clock.GetUtcNow());

    [Fact]
    public async Task SecondClaimFromAnotherContextIsRefusedWhileInProgress()
    {
        var first = await NewStore().ClaimAsync(Candidate("pay:1"), TimeSpan.FromMinutes(2), default);
        var second = await NewStore().ClaimAsync(Candidate("pay:1"), TimeSpan.FromMinutes(2), default);

        Assert.Equal(ClaimOutcome.Acquired, first.Outcome);
        Assert.Equal(ClaimOutcome.InProgress, second.Outcome);
        Assert.Equal(first.Operation.ProviderRequestId, second.Operation.ProviderRequestId);
    }

    [Fact]
    public async Task ConcurrentClaimsYieldExactlyOneOwner()
    {
        var results = await Task.WhenAll(
            NewStore().ClaimAsync(Candidate("settle:7"), TimeSpan.FromMinutes(2), default),
            NewStore().ClaimAsync(Candidate("settle:7"), TimeSpan.FromMinutes(2), default),
            NewStore().ClaimAsync(Candidate("settle:7"), TimeSpan.FromMinutes(2), default));

        Assert.Single(results, r => r.Outcome == ClaimOutcome.Acquired);
    }

    [Fact]
    public async Task SucceededClaimIsReportedAsAlreadySucceeded()
    {
        var store = NewStore();
        var claim = await store.ClaimAsync(Candidate("refund:1:k"), TimeSpan.FromMinutes(2), default);
        claim.Operation.MarkSucceeded("REFUND-1", _clock.GetUtcNow());
        await store.SaveAsync(claim.Operation, default);

        var again = await NewStore().ClaimAsync(Candidate("refund:1:k"), TimeSpan.FromMinutes(2), default);

        Assert.Equal(ClaimOutcome.AlreadySucceeded, again.Outcome);
        Assert.Equal("REFUND-1", again.Operation.ResultReference);
    }

    [Fact]
    public async Task UnknownOutcomeIsResumedWithTheStoredProviderKey()
    {
        var store = NewStore();
        var claim = await store.ClaimAsync(Candidate("settle:9"), TimeSpan.FromMinutes(2), default);
        claim.Operation.MarkUnknown(_clock.GetUtcNow());
        await store.SaveAsync(claim.Operation, default);

        var resumed = await NewStore().ClaimAsync(Candidate("settle:9"), TimeSpan.FromMinutes(2), default);

        Assert.Equal(ClaimOutcome.Resumed, resumed.Outcome);
        Assert.Equal(claim.Operation.ProviderRequestId, resumed.Operation.ProviderRequestId);
    }

    [Fact]
    public async Task AbandonedInProgressClaimIsResumedAfterItGoesStale()
    {
        await NewStore().ClaimAsync(Candidate("pay:3"), TimeSpan.FromMinutes(2), default);
        _clock.Now += TimeSpan.FromMinutes(3);

        var resumed = await NewStore().ClaimAsync(Candidate("pay:3"), TimeSpan.FromMinutes(2), default);

        Assert.Equal(ClaimOutcome.Resumed, resumed.Outcome);
    }

    [Fact]
    public async Task ReleasedClaimCanBeTakenAgain()
    {
        var store = NewStore();
        var claim = await store.ClaimAsync(Candidate("pay:4"), TimeSpan.FromMinutes(2), default);
        await store.ReleaseAsync(claim.Operation, default);

        var again = await NewStore().ClaimAsync(Candidate("pay:4"), TimeSpan.FromMinutes(2), default);

        Assert.Equal(ClaimOutcome.Acquired, again.Outcome);
    }
}
