using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.BillingTests;

public class ClaimedBillingWriterTests
{
    private readonly FakeClaimStore _store = new();
    private readonly BillingCustomer _customer = new(7, "ref");
    private int _created;

    private Task<ClaimedBillingWriter.Result<BillingCustomer>> WriteAsync(Func<Task<BillingCustomer>> create, BillingCustomer? found = null)
    {
        var timings = new BillingTimings { DuplicateWait = TimeSpan.Zero };
        var writer = new ClaimedBillingWriter(_store, TimeProvider.System, timings, Substitute.For<IAppLogger<ClaimedBillingWriter>>());
        return writer.WriteOnceAsync("site", BillingClaimKind.Customer, "ref", "ref",
            _ => Task.FromResult(found), () => { _created++; return create(); }, c => c.Id, CancellationToken.None);
    }

    [Fact]
    public async Task ReturnsTheRecordEvenWhenRecordingItFails()
    {
        _store.FailUpdates = true;

        var result = await WriteAsync(() => Task.FromResult(_customer));

        Assert.True(result.Created);
        Assert.Equal(_customer, result.Value);
        Assert.Equal(BillingClaimState.Pending, _store.Claim!.State);
    }

    [Fact]
    public async Task DoesNotWriteWhenTheClaimCannotBeStored()
    {
        _store.FailInserts = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => WriteAsync(() => Task.FromResult(_customer)));

        Assert.Equal(0, _created);
    }

    [Fact]
    public async Task KeepsTheClaimWhenAnUnexpectedErrorHidesTheOutcome()
    {
        await Assert.ThrowsAsync<NullReferenceException>(() => WriteAsync(() => throw new NullReferenceException()));

        Assert.Equal(BillingClaimState.Unknown, _store.Claim!.State);
    }

    [Theory]
    [InlineData(BillingFailure.ProviderFailure)]
    [InlineData(BillingFailure.Unavailable)]
    [InlineData(BillingFailure.Rejected)]
    public async Task ReleasesTheClaimWhenTheProviderDidNotAct(BillingFailure failure)
    {
        await Assert.ThrowsAsync<BillingException>(() => WriteAsync(() => throw new BillingException(failure, "no")));

        Assert.Null(_store.Claim);
    }

    [Fact]
    public async Task TreatsARefusalOfATakenReferenceAsExisting()
    {
        var result = await WriteAsync(() => throw new BillingException(BillingFailure.Rejected, "reference taken"), found: _customer);

        Assert.False(result.Created);
        Assert.Equal(_customer, result.Value);
        Assert.Equal(BillingClaimState.Completed, _store.Claim!.State);
    }

    [Fact]
    public async Task DoesNotWriteWhileAnotherRequestHoldsTheClaim()
    {
        _store.Claim = new BillingClaim("site", BillingClaimKind.Customer, "ref", "ref", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));

        var result = await WriteAsync(() => Task.FromResult(_customer));

        Assert.Null(result.Value);
        Assert.Equal(0, _created);
    }

    private sealed class FakeClaimStore : IBillingClaimStore
    {
        public BillingClaim? Claim { get; set; }
        public bool FailInserts { get; set; }
        public bool FailUpdates { get; set; }

        public Task<bool> TryClaimAsync(BillingClaim claim, CancellationToken cancellationToken)
        {
            if (FailInserts) throw new InvalidOperationException("store down");
            if (Claim != null) return Task.FromResult(false);
            Claim = claim;
            return Task.FromResult(true);
        }

        public Task<BillingClaim?> GetAsync(string id, CancellationToken cancellationToken) => Task.FromResult(Claim);

        public Task<bool> TryUpdateAsync(BillingClaim claim, Action<BillingClaim> change, CancellationToken cancellationToken)
        {
            if (FailUpdates) throw new InvalidOperationException("store down");
            change(claim);
            return Task.FromResult(true);
        }

        public Task<bool> TryReleaseAsync(BillingClaim claim, CancellationToken cancellationToken)
        {
            Claim = null;
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<BillingClaim>> ListUnsettledAsync(string scope, DateTimeOffset now, int limit, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
