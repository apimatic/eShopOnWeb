using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Data;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class SettleOutstanding
{
    private const string UserName = "shopper@example.com";
    private static readonly string CustomerReference = BillingReferences.ForCustomer(UserName);
    private static readonly string Reference = BillingReferences.ForSubscription(CustomerReference, "gold", 1);

    private readonly IBillingGateway _gateway = Substitute.For<IBillingGateway>();
    private readonly SettableClock _clock = new();
    private readonly BillingClaimStore _store;
    private readonly SubscriptionService _service;

    public SettleOutstanding()
    {
        var options = new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        _store = new BillingClaimStore(new CatalogContext(options));
        _service = new SubscriptionService(_gateway, _store, Substitute.For<IAppLogger<SubscriptionService>>(), _clock, new SubscriptionTimings());

        _gateway.ListPlansAsync(default).ReturnsForAnyArgs(
            new PlanCatalog(new[] { new SubscriptionPlan("gold", "Gold", null, 100, "USD", 1, "month") }, false));
        _gateway.FindCustomerAsync(CustomerReference, Arg.Any<CancellationToken>()).Returns(new BillingCustomer(7, CustomerReference));
        _gateway.ListSubscriptionsAsync(7, Arg.Any<CancellationToken>()).Returns(Array.Empty<PlanSubscription>());
    }

    [Fact]
    public async Task CompletesAClaimTheProviderKnows()
    {
        await AddUnknownClaimAsync();
        _gateway.FindSubscriptionAsync(Reference, Arg.Any<CancellationToken>()).Returns(Subscription("active"));

        await _service.SettleOutstandingAsync(default);

        var claim = await _store.FindAsync(Reference);
        Assert.Equal(BillingClaimStatus.Completed, claim!.Status);
        Assert.Equal(42, claim.ProviderId);
    }

    [Fact]
    public async Task ReleasesAnAbsentWriteOnlyOnceItCanNoLongerArrive()
    {
        await AddUnknownClaimAsync();

        await _service.SettleOutstandingAsync(default);
        Assert.NotNull(await _store.FindAsync(Reference));

        _clock.Now += BillingClaim.SettlementWindow;
        await _service.SettleOutstandingAsync(default);
        Assert.Null(await _store.FindAsync(Reference));
    }

    [Fact]
    public async Task KeepsTheClaimWhenTheProviderCannotBeAsked()
    {
        await AddUnknownClaimAsync();
        _clock.Now += BillingClaim.SettlementWindow;
        _gateway.FindSubscriptionAsync(default!, default)
            .ThrowsAsyncForAnyArgs(new BillingException(BillingFailure.ProviderUnavailable, "down"));

        await _service.SettleOutstandingAsync(default);

        Assert.NotNull(await _store.FindAsync(Reference));
    }

    [Fact]
    public async Task SubscribeTakesOverAnAbandonedClaim()
    {
        await _store.TryAddAsync(new BillingClaim(Reference, BillingClaimKind.Subscription, _clock.Now));
        _clock.Now += BillingClaim.SettlementWindow;
        _gateway.CreateSubscriptionAsync(7, "gold", Reference, Arg.Any<CancellationToken>()).Returns(Subscription("active"));

        var result = await _service.SubscribeAsync(UserName, "gold", default);

        Assert.Equal(SubscribeOutcome.Created, result.Outcome);
        Assert.Equal(BillingClaimStatus.Completed, (await _store.FindAsync(Reference))!.Status);
    }

    [Fact]
    public async Task SubscribeDoesNotRepeatARecentCreateTheProviderDoesNotShowYet()
    {
        var claim = new BillingClaim(Reference, BillingClaimKind.Subscription, _clock.Now);
        await _store.TryAddAsync(claim);
        await _store.TryUpdateAsync(claim, c => c.Complete(42));

        var result = await _service.SubscribeAsync(UserName, "gold", default);

        Assert.Equal(SubscribeOutcome.Pending, result.Outcome);
        await _gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!, default);
    }

    [Fact]
    public async Task SubscribeReleasesTheClaimWhenTheLookupBeforeTheCreateFails()
    {
        _gateway.FindSubscriptionAsync(default!, default)
            .ThrowsAsyncForAnyArgs(new BillingException(BillingFailure.ProviderUnavailable, "down"));

        await Assert.ThrowsAsync<BillingException>(() => _service.SubscribeAsync(UserName, "gold", default));

        Assert.Null(await _store.FindAsync(Reference));
    }

    [Fact]
    public async Task StoreRefusesAStaleChange()
    {
        await AddUnknownClaimAsync();
        var mine = (await _store.FindAsync(Reference))!;
        var theirs = (await _store.FindAsync(Reference))!;

        Assert.True(await _store.TryUpdateAsync(theirs, c => c.Renew(_clock.Now)));
        Assert.False(await _store.TryRemoveAsync(mine));
        Assert.False(await _store.TryAddAsync(new BillingClaim(Reference, BillingClaimKind.Subscription, _clock.Now)));
        Assert.Equal(BillingClaimStatus.Pending, (await _store.FindAsync(Reference))!.Status);
    }

    private async Task AddUnknownClaimAsync()
    {
        var claim = new BillingClaim(Reference, BillingClaimKind.Subscription, _clock.Now);
        await _store.TryAddAsync(claim);
        await _store.TryUpdateAsync(claim, c => c.MarkUnknown());
    }

    private static PlanSubscription Subscription(string state) =>
        new(42, Reference, 7, "gold", "Gold", 100, "USD", 1, "month", state, null, false);

    private sealed class SettableClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
