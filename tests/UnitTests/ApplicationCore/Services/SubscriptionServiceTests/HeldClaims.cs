using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class HeldClaims
{
    private const string User = "demo@example.com";
    private const string Plan = "gold";
    private const int CustomerId = 7;

    private static readonly DateTimeOffset Expired = DateTimeOffset.UtcNow.AddMinutes(-1);
    private static readonly DateTimeOffset NotExpired = DateTimeOffset.UtcNow.AddMinutes(5);

    private readonly string _reference = BillingReferences.ForNextSubscription(User, Plan, Array.Empty<CustomerSubscription>());
    private readonly IBillingGateway _gateway = Substitute.For<IBillingGateway>();
    private readonly IBillingClaimStore _claims = Substitute.For<IBillingClaimStore>();
    private readonly SubscriptionService _service;

    public HeldClaims()
    {
        var plan = new SubscriptionPlan(Plan, "Gold", null, 100, null, 1, "month", false);
        _gateway.ListPlansAsync(default).ReturnsForAnyArgs(new SubscriptionPlanList(new[] { plan }, false));
        _gateway.FindCustomerAsync(default!, default).ReturnsForAnyArgs(CustomerId);
        _gateway.ListSubscriptionsAsync(default, default).ReturnsForAnyArgs(Array.Empty<CustomerSubscription>());
        _gateway.CreateSubscriptionAsync(default, default!, default!).ReturnsForAnyArgs(Subscription(_reference));
        _claims.TryTakeOverAsync(default!, default).ReturnsForAnyArgs(true);

        var timings = new BillingTimings { DuplicateWait = TimeSpan.FromMilliseconds(50), DuplicatePollInterval = TimeSpan.FromMilliseconds(10) };
        _service = new SubscriptionService(_gateway, _claims, timings, TimeProvider.System, Substitute.For<IAppLogger<SubscriptionService>>());
    }

    [Fact]
    public async Task TakesOverAbandonedClaimWhenNothingWasCreated()
    {
        Hold(Claim(Expired));

        var result = await _service.SubscribeAsync(User, Plan);

        Assert.Equal(SubscribeStatus.Created, result.Status);
        await _gateway.Received(1).CreateSubscriptionAsync(CustomerId, Plan, _reference);
    }

    [Fact]
    public async Task AdoptsWhatAbandonedClaimCreated()
    {
        Hold(Claim(Expired));
        _gateway.FindSubscriptionAsync(default!, default).ReturnsForAnyArgs(Subscription(_reference));

        var result = await _service.SubscribeAsync(User, Plan);

        Assert.Equal(SubscribeStatus.AlreadySubscribed, result.Status);
        await _claims.Received(1).CompleteAsync(Arg.Any<BillingClaim>(), 42);
        await _gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!);
    }

    [Fact]
    public async Task DoesNotCreateWhenAnotherRequestTakesOverFirst()
    {
        Hold(Claim(Expired));
        _claims.TryTakeOverAsync(default!, default).ReturnsForAnyArgs(false);

        var result = await _service.SubscribeAsync(User, Plan);

        Assert.Equal(SubscribeStatus.Pending, result.Status);
        await _gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!);
    }

    [Fact]
    public async Task ReportsPendingWhileAnotherRequestIsAtWork()
    {
        Hold(Claim(NotExpired));

        var result = await _service.SubscribeAsync(User, Plan);

        Assert.Equal(SubscribeStatus.Pending, result.Status);
        await _gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!);
    }

    [Fact]
    public async Task SettlingKeepsClaimWhenBillingSystemCannotBeAsked()
    {
        _claims.ListUnsettledAsync(default, default, default).ReturnsForAnyArgs(new[] { Claim(Expired) });
        _gateway.FindSubscriptionAsync(default!, default).ReturnsForAnyArgs<CustomerSubscription?>(
            _ => throw new BillingException(BillingFailure.Unavailable, "down"));

        await _service.SettleClaimsAsync();

        await _claims.DidNotReceiveWithAnyArgs().ReleaseAsync(default!);
        await _claims.DidNotReceiveWithAnyArgs().CompleteAsync(default!, default);
    }

    private void Hold(BillingClaim claim) => _claims.FindAsync(_reference, Arg.Any<CancellationToken>()).Returns(claim);

    private BillingClaim Claim(DateTimeOffset leaseExpiresAt) => new(_reference, BillingClaimKind.Subscription, leaseExpiresAt);

    private static CustomerSubscription Subscription(string reference) =>
        new(42, reference, Plan, "Gold", 100, "USD", 1, "month", "active", false, false, null, null);
}
