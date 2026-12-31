using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private const string UserName = "shopper@example.com";
    private static readonly SubscriptionPlan Plan = new("gold", "Gold", null, 10m, 1, "month", "family");
    private static readonly string CustomerReference = BillingReferences.ForCustomer(UserName);
    private static readonly string FirstReference = BillingReferences.ForNextSubscription(CustomerReference, Plan, []);

    private readonly ISubscriptionBillingGateway _gateway = Substitute.For<ISubscriptionBillingGateway>();
    private readonly ISubscriptionClaimStore _claims = Substitute.For<ISubscriptionClaimStore>();
    private readonly IShopperEmailLookup _emails = Substitute.For<IShopperEmailLookup>();

    public Subscribe()
    {
        _gateway.ListPlansAsync(default).ReturnsForAnyArgs(new SubscriptionPlanList([Plan], false));
        _gateway.FindCustomerAsync(CustomerReference, Arg.Any<CancellationToken>()).Returns(new BillingCustomer(7, CustomerReference));
        _gateway.ListSubscriptionsAsync(7, Arg.Any<CancellationToken>()).Returns([]);
        _gateway.CreateSubscriptionAsync(default!, default).ReturnsForAnyArgs(call =>
            Subscription(call.Arg<NewSubscription>()?.Reference, live: true));
        _claims.RecordReferenceAsync(default!, default!, default).ReturnsForAnyArgs(true);
        GivenClaim();
    }

    private SubscriptionService Service => new(_gateway, _claims, _emails, TimeProvider.System,
        Substitute.For<IAppLogger<SubscriptionService>>());

    private static CustomerSubscription Subscription(string? reference, bool live, string plan = "gold") =>
        new(1, reference, live ? "active" : "canceled", live, plan, plan, "family", 10m, "USD", 1, "month", null, false);

    private void GivenClaim(string? previousReference = null, TimeSpan? unknownFor = null) =>
        _claims.TryClaimAsync(CustomerReference, Arg.Any<CancellationToken>()).Returns(new SubscriptionClaimAttempt(
            CustomerReference, Guid.NewGuid(), previousReference, DateTimeOffset.UtcNow - unknownFor));

    private Task AssertNothingCreated() => _gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default!, default);

    [Fact]
    public async Task CreatesSubscriptionAndCompletesClaim()
    {
        var result = await Service.SubscribeAsync(UserName, "GOLD");

        Assert.True(result.Created);
        await _gateway.Received(1).CreateSubscriptionAsync(new NewSubscription(7, "gold", FirstReference), Arg.Any<CancellationToken>());
        await _claims.Received(1).CompleteAsync(Arg.Any<SubscriptionClaimAttempt>(), 7, 1, FirstReference);
    }

    [Fact]
    public async Task ReturnsLiveSubscriptionInsteadOfCreatingAnother()
    {
        _gateway.ListSubscriptionsAsync(7, Arg.Any<CancellationToken>()).Returns([Subscription(FirstReference, live: true)]);

        var result = await Service.SubscribeAsync(UserName, "gold");

        Assert.False(result.Created);
        await AssertNothingCreated();
    }

    [Fact]
    public async Task ChecksLastReferenceWhenListDoesNotShowIt()
    {
        GivenClaim(FirstReference);
        _gateway.FindSubscriptionAsync(7, FirstReference, Arg.Any<CancellationToken>()).Returns(Subscription(FirstReference, live: true));

        Assert.False((await Service.SubscribeAsync(UserName, "gold")).Created);
        await AssertNothingCreated();
    }

    [Fact]
    public async Task UsesNewReferenceAfterEarlierSubscriptionEnded()
    {
        _gateway.ListSubscriptionsAsync(7, Arg.Any<CancellationToken>()).Returns([Subscription(FirstReference, live: false)]);

        var result = await Service.SubscribeAsync(UserName, "gold");

        Assert.True(result.Created);
        Assert.Equal(FirstReference[..^1] + "2", result.Subscription.Reference);
    }

    [Theory]
    [InlineData("other")]
    [InlineData("")]
    public async Task RejectsPlanThatIsNotOffered(string planHandle)
    {
        await Assert.ThrowsAsync<PlanNotOfferedException>(() => Service.SubscribeAsync(UserName, planHandle));

        await _claims.DidNotReceiveWithAnyArgs().TryClaimAsync(default!, default);
    }

    [Fact]
    public async Task DoesNotCallPlanUnknownWhenListWasCutShort()
    {
        _gateway.ListPlansAsync(default).ReturnsForAnyArgs(new SubscriptionPlanList([Plan], true));

        var ex = await Assert.ThrowsAsync<BillingException>(() => Service.SubscribeAsync(UserName, "other"));

        Assert.Equal(BillingFailure.Unavailable, ex.Failure);
    }

    [Fact]
    public async Task SendsNothingWhenClaimWasLost()
    {
        _claims.RecordReferenceAsync(default!, default!, default).ReturnsForAnyArgs(false);

        await Assert.ThrowsAsync<DuplicateException>(() => Service.SubscribeAsync(UserName, "gold"));

        await AssertNothingCreated();
    }

    [Fact]
    public async Task ReleasesClaimWhenRefused()
    {
        _gateway.CreateSubscriptionAsync(default!, default).ThrowsAsyncForAnyArgs(new BillingException(BillingFailure.Rejected, "no"));

        await Assert.ThrowsAsync<BillingException>(() => Service.SubscribeAsync(UserName, "gold"));

        await _claims.Received(1).ReleaseAsync(Arg.Any<SubscriptionClaimAttempt>());
    }

    [Fact]
    public async Task KeepsClaimWhenOutcomeIsUnknown()
    {
        _gateway.CreateSubscriptionAsync(default!, default).ThrowsAsyncForAnyArgs(new BillingException(BillingFailure.OutcomeUnknown, "?"));

        await Assert.ThrowsAsync<BillingException>(() => Service.SubscribeAsync(UserName, "gold"));

        await _claims.ReceivedWithAnyArgs(1).MarkOutcomeUnknownAsync(default!, default);
        await _claims.DidNotReceiveWithAnyArgs().ReleaseAsync(default!);
    }

    [Fact]
    public async Task DoesNotResendWhileEarlierWriteMayStillArrive()
    {
        GivenClaim(FirstReference, unknownFor: TimeSpan.FromSeconds(30));

        var ex = await Assert.ThrowsAsync<BillingException>(() => Service.SubscribeAsync(UserName, "gold"));

        Assert.Equal(BillingFailure.OutcomeUnknown, ex.Failure);
        await AssertNothingCreated();
        await _claims.Received(1).MarkOutcomeUnknownAsync(Arg.Any<SubscriptionClaimAttempt>(),
            Arg.Is<DateTimeOffset>(since => since < DateTimeOffset.UtcNow.AddSeconds(-29)));
    }

    [Fact]
    public async Task ResendsSameReferenceOnceEarlierWriteCanNoLongerArrive()
    {
        GivenClaim(FirstReference, unknownFor: SubscriptionService.ClaimLease);

        var result = await Service.SubscribeAsync(UserName, "gold");

        Assert.Equal(FirstReference, result.Subscription.Reference);
    }

    [Fact]
    public async Task FailedReadDoesNotDiscardEarlierUnknownOutcome()
    {
        GivenClaim(FirstReference, unknownFor: TimeSpan.FromSeconds(30));
        _gateway.FindCustomerAsync(default!, default).ThrowsAsyncForAnyArgs(BillingException.Unavailable());

        await Assert.ThrowsAsync<BillingException>(() => Service.SubscribeAsync(UserName, "gold"));

        await _claims.DidNotReceiveWithAnyArgs().ReleaseAsync(default!);
    }

    [Fact]
    public async Task ReportsSuccessEvenWhenItCannotBeRecorded()
    {
        _claims.CompleteAsync(default!, default, default, default).ThrowsAsyncForAnyArgs(new InvalidOperationException());

        Assert.True((await Service.SubscribeAsync(UserName, "gold")).Created);
    }

    [Theory]
    [InlineData("billing@example.com", "shopper@example.com", "billing@example.com")]
    [InlineData(null, "shopper@example.com", "shopper@example.com")]
    public async Task CreatesCustomerWithAccountEmail(string? accountEmail, string userName, string expected)
    {
        _gateway.FindCustomerAsync(default!, default).ReturnsForAnyArgs((BillingCustomer?)null);
        _gateway.CreateCustomerAsync(default!, default).ReturnsForAnyArgs(new BillingCustomer(7, CustomerReference));
        _emails.FindEmailAsync(userName).Returns(accountEmail);

        await Service.SubscribeAsync(userName, "gold");

        await _gateway.Received(1).CreateCustomerAsync(
            Arg.Is<NewBillingCustomer>(customer => customer.Email == expected && customer.Reference == CustomerReference),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RefusesShopperWithoutEmail()
    {
        _claims.TryClaimAsync(default!, default).ReturnsForAnyArgs(new SubscriptionClaimAttempt("ref", Guid.NewGuid(), null, null));
        _gateway.FindCustomerAsync(default!, default).ReturnsForAnyArgs((BillingCustomer?)null);

        var ex = await Assert.ThrowsAsync<BillingException>(() => Service.SubscribeAsync("no-email", "gold"));

        Assert.Equal(BillingFailure.Rejected, ex.Failure);
    }

    [Fact]
    public void CustomerReferenceIgnoresCaseAndHidesUserName()
    {
        Assert.Equal(CustomerReference, BillingReferences.ForCustomer(" SHOPPER@example.com "));
        Assert.Matches("^eshop-[0-9a-f]{32}$", CustomerReference);
    }
}
