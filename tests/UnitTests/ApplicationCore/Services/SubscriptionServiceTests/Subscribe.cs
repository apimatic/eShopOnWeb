using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe : IDisposable
{
    private readonly SubscriptionServiceFixture _fixture = new();

    private FakeBillingGateway Billing => _fixture.Billing;

    public void Dispose() => _fixture.Dispose();

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForNewShopper()
    {
        var result = await _fixture.Subscribe();

        Assert.Equal(SubscribeOutcome.Created, result.Outcome);
        Assert.Equal("pro", result.Subscription!.PlanHandle);
        Assert.Equal("shopper@example.com", Assert.Single(Billing.Customers).Key);
        Assert.Single(Billing.Subscriptions);
    }

    [Fact]
    public async Task ReturnsExistingSubscriptionWhenRepeated()
    {
        var first = await _fixture.Subscribe();
        var second = await _fixture.Subscribe();

        Assert.Equal(SubscribeOutcome.AlreadySubscribed, second.Outcome);
        Assert.Equal(first.Subscription!.Id, second.Subscription!.Id);
        Assert.Equal(1, Billing.CustomerCreates);
        Assert.Equal(1, Billing.SubscriptionCreates);
    }

    [Fact]
    public async Task WritesOnceWhenRequestsArriveTogether()
    {
        Billing.WriteDelay = TimeSpan.FromMilliseconds(400);

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(() => _fixture.Subscribe())));

        Assert.Equal(1, Billing.CustomerCreates);
        Assert.Equal(1, Billing.SubscriptionCreates);
        Assert.Single(results, r => r.Outcome == SubscribeOutcome.Created);
        Assert.Single(results.Select(r => r.Subscription!.Id).Distinct());
    }

    [Fact]
    public async Task RefusesPlanThatIsNotOfferedBeforeWritingAnything()
    {
        var ex = await Assert.ThrowsAsync<BillingException>(() => _fixture.Subscribe("enterprise"));

        Assert.Equal(BillingError.UnknownPlan, ex.Error);
        Assert.Equal(0, Billing.CustomerCreates);
        Assert.Equal(0, Billing.SubscriptionCreates);
    }

    [Fact]
    public async Task ReportsCreatedWhenLostAnswerTurnsOutToHaveLanded()
    {
        Billing.NextSubscriptionFailure = Lost();
        Billing.FailureStillLands = true;

        var result = await _fixture.Subscribe();

        Assert.Equal(SubscribeOutcome.Created, result.Outcome);
        Assert.Single(Billing.Subscriptions);
    }

    [Fact]
    public async Task StaysPendingAfterAnUnconfirmedWriteAndRetriesOnlyOnceItIsOld()
    {
        Billing.NextSubscriptionFailure = Lost();

        Assert.Equal(SubscribeOutcome.Pending, (await _fixture.Subscribe()).Outcome);
        Assert.Equal(SubscribeOutcome.Pending, (await _fixture.Subscribe()).Outcome);
        Assert.Equal(1, Billing.SubscriptionCreates);

        _fixture.Clock.Advance(TimeSpan.FromMinutes(3));
        var result = await _fixture.Subscribe();

        Assert.Equal(SubscribeOutcome.Created, result.Outcome);
        Assert.Equal(2, Billing.SubscriptionCreates);
    }

    [Fact]
    public async Task RecordsAnUnconfirmedCustomerAsUnknownAndSettlesItNextTime()
    {
        Billing.NextCustomerFailure = Lost();

        await Assert.ThrowsAsync<BillingException>(() => _fixture.Subscribe());
        var claim = Assert.Single(await _fixture.Claims.ListByKeyPrefixAsync("customer:", CancellationToken.None));
        Assert.Equal(BillingClaimState.Unknown, claim.State);

        var result = await _fixture.Subscribe();

        Assert.Equal(SubscribeOutcome.Created, result.Outcome);
        Assert.Single(Billing.Customers);
        Assert.Empty(await _fixture.Claims.ListByKeyPrefixAsync("customer:", CancellationToken.None));
    }

    [Fact]
    public async Task AllowsAnotherAttemptAfterARefusal()
    {
        Billing.NextSubscriptionFailure = new BillingException(BillingError.Rejected, "No.");

        await Assert.ThrowsAsync<BillingException>(() => _fixture.Subscribe());
        var result = await _fixture.Subscribe();

        Assert.Equal(SubscribeOutcome.Created, result.Outcome);
        Assert.Single(Billing.Subscriptions);
    }

    [Fact]
    public async Task AllowsResubscribingOnceTheSubscriptionHasEnded()
    {
        var first = await _fixture.Subscribe();
        Billing.EndAllSubscriptions();

        var second = await _fixture.Subscribe();

        Assert.Equal(SubscribeOutcome.Created, second.Outcome);
        Assert.NotEqual(first.Subscription!.Id, second.Subscription!.Id);
    }

    [Fact]
    public async Task ListingSettlesAnUnconfirmedWrite()
    {
        Billing.NextSubscriptionFailure = Lost();
        await _fixture.Subscribe();
        _fixture.Clock.Advance(TimeSpan.FromMinutes(3));

        var mine = await _fixture.Service.GetSubscriptionsAsync(_fixture.Shopper, CancellationToken.None);

        Assert.Empty(mine);
        Assert.Empty(await _fixture.Claims.ListByKeyPrefixAsync("subscription:", CancellationToken.None));
    }

    [Fact]
    public async Task ListingForShopperWithoutBillingAccountCreatesNothing()
    {
        var mine = await _fixture.Service.GetSubscriptionsAsync(_fixture.Shopper, CancellationToken.None);

        Assert.Empty(mine);
        Assert.Equal(0, Billing.CustomerCreates);
    }

    [Fact]
    public async Task ClaimStoreRefusesASecondClaimAndAStaleWriter()
    {
        var claims = _fixture.Claims;
        var first = new BillingClaim("key", "first", DateTimeOffset.UtcNow);

        Assert.True(await claims.TryAddAsync(first, CancellationToken.None));
        Assert.False(await claims.TryAddAsync(new BillingClaim("key", "second", DateTimeOffset.UtcNow),
            CancellationToken.None));

        var takeover = new BillingClaim("key", "third", DateTimeOffset.UtcNow);
        Assert.True(await claims.TryUpdateAsync(takeover, "first", CancellationToken.None));
        Assert.False(await claims.TryRemoveAsync(first, CancellationToken.None));
        Assert.Equal("third", (await claims.GetAsync("key", CancellationToken.None))!.Reference);
    }

    private static BillingException Lost() =>
        new(BillingError.Unavailable, "No answer.", outcomeUnknown: true);
}
