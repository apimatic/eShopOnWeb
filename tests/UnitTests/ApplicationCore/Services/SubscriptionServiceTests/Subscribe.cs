using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private const int CustomerId = 7;
    private static readonly BillingUser Shopper = new("Jane.Doe@example.com", "jane.doe@example.com");
    private static readonly BillingPlan Pro = new("pro", "Pro", null, 29900, 1, "month", null, null, false);

    private readonly IBillingGateway _billing = Substitute.For<IBillingGateway>();
    private readonly ISubscriptionClaimStore _claims = Substitute.For<ISubscriptionClaimStore>();
    private SubscriptionClaim? _held;

    public Subscribe()
    {
        _billing.ListPlansAsync(default).ReturnsForAnyArgs(new PlanCatalog(new[] { Pro }, false));
        _billing.FindCustomerIdAsync(default!, default).ReturnsForAnyArgs(CustomerId);
        _billing.ListSubscriptionsAsync(default, default).ReturnsForAnyArgs(Array.Empty<BillingSubscription>());
        _billing.CreateSubscriptionAsync(default, default!, default!).ReturnsForAnyArgs(Subscription("active"));

        // A claim store with room for one subscription claim.
        _claims.TryAddAsync(Arg.Any<SubscriptionClaim>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            if (_held is not null) return false;
            _held = call.Arg<SubscriptionClaim>();
            return true;
        });
        _claims.FindSubscriptionClaimAsync(default!, default!, default).ReturnsForAnyArgs(_ => _held);
        _claims.ReleaseAsync(Arg.Any<SubscriptionClaim>()).Returns(_ =>
        {
            _held = null;
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task RefusesWhileAnotherRequestHoldsARecentClaim()
    {
        _held = Claim(age: TimeSpan.FromSeconds(5));

        await Assert.ThrowsAsync<SubscriptionInProgressException>(() => Service().SubscribeAsync(Shopper, "pro"));

        await _billing.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!);
    }

    [Fact]
    public async Task TakesOverAnAbandonedClaim()
    {
        _held = Claim(age: SubscriptionService.StaleClaimAfter);

        var result = await Service().SubscribeAsync(Shopper, "pro");

        Assert.True(result.Created);
        Assert.Equal(SubscriptionClaimStatus.Completed, _held!.Status);
    }

    [Fact]
    public async Task SubscribesAgainAfterThePreviousSubscriptionWasCanceled()
    {
        _held = Claim(age: TimeSpan.Zero);
        _held.Complete(1);
        _billing.ListSubscriptionsAsync(default, default).ReturnsForAnyArgs(new[] { Subscription("canceled") });

        var result = await Service().SubscribeAsync(Shopper, "pro");

        Assert.True(result.Created);
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData(null)]
    public async Task ReturnsTheExistingSubscriptionWhenItIsNotKnownToBeOver(string? state)
    {
        _billing.ListSubscriptionsAsync(default, default).ReturnsForAnyArgs(new[] { Subscription(state) });

        var result = await Service().SubscribeAsync(Shopper, "pro");

        Assert.False(result.Created);
        await _billing.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!);
    }

    [Fact]
    public async Task MarksTheClaimUnknownWhenTheOutcomeCannotBeSettled()
    {
        _billing.CreateSubscriptionAsync(default, default!, default!)
            .ReturnsForAnyArgs<BillingSubscription>(_ => throw new BillingOutcomeUnknownException());

        await Assert.ThrowsAsync<BillingOutcomeUnknownException>(() => Service().SubscribeAsync(Shopper, "pro"));

        Assert.Equal(SubscriptionClaimStatus.Unknown, _held!.Status);
    }

    private SubscriptionService Service() => new(_billing, _claims, new SubscriptionLocks(), TimeProvider.System,
        Substitute.For<IAppLogger<SubscriptionService>>());

    private static SubscriptionClaim Claim(TimeSpan age) =>
        new(Shopper.CustomerReference, "pro", DateTimeOffset.UtcNow - age);

    private static BillingSubscription Subscription(string? state) =>
        new(1, "ref", state, "pro", "Pro", 29900, "USD", 1, "month", null, false, null);
}
