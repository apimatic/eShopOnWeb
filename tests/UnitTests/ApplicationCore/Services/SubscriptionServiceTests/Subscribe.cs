using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private static readonly BillingBuyer Buyer = new("demouser@microsoft.com", "demouser@microsoft.com", "Demo", "User");
    private static readonly string CustomerReference = BillingReferences.ForCustomer(Buyer.BuyerId);
    private static readonly string CustomerClaim = BillingClaim.KeyFor(BillingClaimKind.Customer, CustomerReference);
    private static readonly string SubscriptionClaim =
        BillingClaim.KeyFor(BillingClaimKind.Subscription, BillingReferences.ForSubscription(CustomerReference, "eshop-pro"));

    private readonly FakeBillingGateway _gateway = new();
    private readonly InMemoryClaimStore _claims = new();
    private readonly ManualClock _clock = new();
    private readonly IAppLogger<SubscriptionService> _logger = Substitute.For<IAppLogger<SubscriptionService>>();
    private SubscriptionServiceOptions _options = new()
    {
        DuplicateWait = TimeSpan.FromSeconds(5),
        DuplicatePollInterval = TimeSpan.FromMilliseconds(10),
        ReconcileTimeout = TimeSpan.FromSeconds(2)
    };

    private SubscriptionService Service() => new(_gateway, _claims, _logger, _clock, _options);

    private static BillingProviderException ConnectionLost() => new(BillingFailureKind.Unavailable, "unreachable");

    [Fact]
    public async Task CreatesTheCustomerAndTheSubscriptionAndRecordsBothClaims()
    {
        var result = await Service().SubscribeAsync(Buyer, "eshop-pro", default);

        Assert.Equal(SubscribeOutcome.Created, result.Outcome);
        Assert.Equal("eshop-pro", result.Subscription!.PlanHandle);
        Assert.Equal(1, _gateway.CreateCustomerCalls);
        Assert.Equal(1, _gateway.CreateSubscriptionCalls);
        Assert.Equal(BillingClaimStatus.Completed, _claims.StatusOf(CustomerClaim));
        Assert.Equal(BillingClaimStatus.Completed, _claims.StatusOf(SubscriptionClaim));
        Assert.Equal(result.Subscription.Id, _claims.ProviderIdOf(SubscriptionClaim));
    }

    [Fact]
    public async Task ARepeatRequestReturnsTheExistingSubscriptionWithoutWriting()
    {
        var first = await Service().SubscribeAsync(Buyer, "eshop-pro", default);

        var second = await Service().SubscribeAsync(Buyer, "eshop-pro", default);

        Assert.Equal(SubscribeOutcome.AlreadySubscribed, second.Outcome);
        Assert.Equal(first.Subscription!.Id, second.Subscription!.Id);
        Assert.Equal(1, _gateway.CreateCustomerCalls);
        Assert.Equal(1, _gateway.CreateSubscriptionCalls);
    }

    [Fact]
    public async Task TheSameUserNameInADifferentCaseIsTheSameCustomer()
    {
        await Service().SubscribeAsync(Buyer, "eshop-pro", default);

        var again = await Service().SubscribeAsync(Buyer with { BuyerId = "DemoUser@Microsoft.com" }, "eshop-pro", default);

        Assert.Equal(SubscribeOutcome.AlreadySubscribed, again.Outcome);
        Assert.Equal(1, _gateway.CustomerCount);
    }

    [Fact]
    public async Task ManyRequestsAtOnceCreateOneCustomerAndOneSubscription()
    {
        _gateway.CreateDelay = TimeSpan.FromMilliseconds(100);

        var results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => Service().SubscribeAsync(Buyer, "eshop-pro", default))));

        Assert.Equal(1, _gateway.CreateCustomerCalls);
        Assert.Equal(1, _gateway.CreateSubscriptionCalls);
        Assert.Equal(1, results.Count(r => r.Outcome == SubscribeOutcome.Created));
        Assert.Equal(7, results.Count(r => r.Outcome == SubscribeOutcome.AlreadySubscribed));
        Assert.Single(results.Select(r => r.Subscription!.Id).Distinct());
    }

    [Fact]
    public async Task ADuplicateThatOutwaitsItsPatienceIsToldPendingAndNeverWrites()
    {
        _gateway.CreateDelay = TimeSpan.FromMilliseconds(600);
        _options = new SubscriptionServiceOptions { DuplicateWait = TimeSpan.Zero, DuplicatePollInterval = TimeSpan.FromMilliseconds(10) };

        var first = Task.Run(() => Service().SubscribeAsync(Buyer, "eshop-pro", default));
        await Task.Delay(150); // the first request now holds the customer claim and is mid-create
        var second = await Service().SubscribeAsync(Buyer, "eshop-pro", default);

        Assert.Equal(SubscribeOutcome.Pending, second.Outcome);
        Assert.Equal(SubscribeOutcome.Created, (await first).Outcome);
        Assert.Equal(1, _gateway.CreateCustomerCalls);
        Assert.Equal(1, _gateway.CreateSubscriptionCalls);
    }

    [Fact]
    public async Task AnUnknownPlanIsRefusedBeforeAnyClaimOrWrite()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => Service().SubscribeAsync(Buyer, "not-offered", default));

        Assert.Equal(0, _claims.Count);
        Assert.Equal(0, _gateway.CreateCustomerCalls);
    }

    [Fact]
    public async Task AHandleMissingFromATruncatedPlanListCannotBeCalledUnknown()
    {
        _gateway.PlansTruncated = true;

        var ex = await Assert.ThrowsAsync<BillingProviderException>(() => Service().SubscribeAsync(Buyer, "maybe-on-a-later-page", default));

        Assert.Equal(BillingFailureKind.Unavailable, ex.Kind);
        Assert.Equal(0, _claims.Count);
    }

    [Fact]
    public async Task APlanThatNeedsAPaymentMethodIsRefusedBeforeAnyWrite()
    {
        _gateway.Plans.Add(new SubscriptionPlan("card-plan", "Card", null, 100, 1, "month", RequiresPaymentMethod: true));

        await Assert.ThrowsAsync<SubscriptionPlanNotSupportedException>(() => Service().SubscribeAsync(Buyer, "card-plan", default));

        Assert.Equal(0, _gateway.CreateCustomerCalls);
    }

    [Fact]
    public async Task ACustomerTheProviderAlreadyHoldsIsAdoptedNotRecreated()
    {
        _gateway.SeedCustomer(CustomerReference); // e.g. created before a restart wiped the local claims

        var result = await Service().SubscribeAsync(Buyer, "eshop-pro", default);

        Assert.Equal(SubscribeOutcome.Created, result.Outcome);
        Assert.Equal(0, _gateway.CreateCustomerCalls);
        Assert.Equal(1, _gateway.CustomerCount);
        Assert.Equal(BillingClaimStatus.Completed, _claims.StatusOf(CustomerClaim));
    }

    [Fact]
    public async Task WhenTheAnswerToTheCreateIsLostTheReReadConfirmsIt()
    {
        _gateway.FailSubscriptionCreateAfterWrite = ConnectionLost();

        var result = await Service().SubscribeAsync(Buyer, "eshop-pro", default);

        Assert.Equal(SubscribeOutcome.Created, result.Outcome);
        Assert.Equal(1, _gateway.CreateSubscriptionCalls);
        Assert.Equal(BillingClaimStatus.Completed, _claims.StatusOf(SubscriptionClaim));
    }

    [Fact]
    public async Task WhenTheCreateOutcomeStaysUnknownTheClaimIsKeptAndSettledLater()
    {
        _gateway.FailSubscriptionCreateBeforeWrite = ConnectionLost();

        var unknown = await Service().SubscribeAsync(Buyer, "eshop-pro", default);

        Assert.Equal(SubscribeOutcome.Pending, unknown.Outcome);
        Assert.Equal(BillingClaimStatus.Unknown, _claims.StatusOf(SubscriptionClaim));

        // Straight away: the earlier write could still land, so nothing may be sent again.
        var tooSoon = await Service().SubscribeAsync(Buyer, "eshop-pro", default);
        Assert.Equal(SubscribeOutcome.Pending, tooSoon.Outcome);
        Assert.Equal(1, _gateway.CreateSubscriptionCalls);

        // Once no request can still be working on it and the provider still has nothing, the claim is
        // void and a fresh attempt may create.
        _clock.Advance(TimeSpan.FromMinutes(2));
        var later = await Service().SubscribeAsync(Buyer, "eshop-pro", default);

        Assert.Equal(SubscribeOutcome.Created, later.Outcome);
        Assert.Equal(2, _gateway.CreateSubscriptionCalls);
        Assert.Equal(1, _gateway.SubscriptionCount);
        Assert.Equal(BillingClaimStatus.Completed, _claims.StatusOf(SubscriptionClaim));
    }

    [Fact]
    public async Task AnUnknownOutcomeThatTurnsOutToHaveLandedIsFoundByTheNextRequest()
    {
        // The write lands, the answer is lost, and the immediate re-read fails as well.
        _gateway.FailSubscriptionCreateAfterWrite = ConnectionLost();
        _gateway.FailSubscriptionLookup = ConnectionLost();
        var unknown = await Service().SubscribeAsync(Buyer, "eshop-pro", default);
        Assert.Equal(SubscribeOutcome.Pending, unknown.Outcome);
        Assert.Equal(BillingClaimStatus.Unknown, _claims.StatusOf(SubscriptionClaim));

        _gateway.FailSubscriptionLookup = null;
        var next = await Service().SubscribeAsync(Buyer, "eshop-pro", default);

        Assert.Equal(SubscribeOutcome.AlreadySubscribed, next.Outcome);
        Assert.Equal(1, _gateway.CreateSubscriptionCalls);
        Assert.Equal(BillingClaimStatus.Completed, _claims.StatusOf(SubscriptionClaim));
    }

    [Fact]
    public async Task WhenTheRequestBudgetRunsOutMidWriteTheOutcomeIsPendingNotFailed()
    {
        _gateway.HangSubscriptionCreate = true;
        _options = new SubscriptionServiceOptions { RequestBudget = TimeSpan.FromMilliseconds(200), ReconcileTimeout = TimeSpan.FromSeconds(2) };

        var result = await Service().SubscribeAsync(Buyer, "eshop-pro", default);

        Assert.Equal(SubscribeOutcome.Pending, result.Outcome);
        Assert.Equal(BillingClaimStatus.Unknown, _claims.StatusOf(SubscriptionClaim));
    }

    [Fact]
    public async Task WhenTheCallerHangsUpMidWriteTheOutcomeIsStillSettled()
    {
        _gateway.HangSubscriptionCreate = true;
        using var caller = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service().SubscribeAsync(Buyer, "eshop-pro", caller.Token));

        // Not left "pending" forever and not silently dropped: recorded as unknown for the next request.
        Assert.Equal(BillingClaimStatus.Unknown, _claims.StatusOf(SubscriptionClaim));
    }

    [Fact]
    public async Task ADefiniteRefusalReleasesTheClaimSoTheNextAttemptCanCreate()
    {
        _gateway.FailSubscriptionCreateBeforeWrite =
            new BillingProviderException(BillingFailureKind.Rejected, "The billing provider rejected the request: nope", 422, new[] { "nope" });

        var ex = await Assert.ThrowsAsync<BillingProviderException>(() => Service().SubscribeAsync(Buyer, "eshop-pro", default));
        Assert.Equal(BillingFailureKind.Rejected, ex.Kind);
        Assert.Null(_claims.StatusOf(SubscriptionClaim));

        var retry = await Service().SubscribeAsync(Buyer, "eshop-pro", default);
        Assert.Equal(SubscribeOutcome.Created, retry.Outcome);
    }

    [Fact]
    public async Task ARefusedCustomerCreateThatMeansAlreadyExistsUsesTheExistingCustomer()
    {
        // Someone outside this application's claims created the customer between our lookup and our create.
        _gateway.FailCustomerCreateBeforeWrite =
            new BillingProviderException(BillingFailureKind.Rejected, "rejected", 422, new[] { "Reference must be unique" });
        var service = Service();
        var racing = Task.Run(async () =>
        {
            await Task.Delay(50);
            _gateway.SeedCustomer(CustomerReference);
        });
        _gateway.CreateDelay = TimeSpan.FromMilliseconds(200);

        var result = await service.SubscribeAsync(Buyer, "eshop-pro", default);
        await racing;

        Assert.Equal(SubscribeOutcome.Created, result.Outcome);
        Assert.Equal(1, _gateway.CustomerCount);
        Assert.Equal(BillingClaimStatus.Completed, _claims.StatusOf(CustomerClaim));
    }

    [Fact]
    public async Task ListingSubscriptionsForSomeoneWithoutACustomerIsEmptyAndCreatesNothing()
    {
        var subscriptions = await Service().ListSubscriptionsAsync(Buyer.BuyerId, default);

        Assert.Empty(subscriptions);
        Assert.Equal(0, _gateway.CreateCustomerCalls);
        Assert.Equal(0, _claims.Count);
    }
}
