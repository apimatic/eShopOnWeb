using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Data;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class SubscriptionServiceTests
{
    private static readonly Subscriber Shopper = new("shopper@example.com", "shopper@example.com");
    private static readonly string CustomerReference = BillingReferences.ForCustomer(Shopper.BuyerId);
    private static readonly string PlanASubscriptionReference = BillingReferences.ForSubscription(CustomerReference, "plan-a");

    private readonly FakeBillingGateway _gateway = new();
    private readonly ManualTimeProvider _time = new();
    private readonly DbContextOptions<CatalogContext> _dbOptions = new DbContextOptionsBuilder<CatalogContext>()
        .UseInMemoryDatabase("Subscriptions-" + Guid.NewGuid())
        .Options;

    private readonly SubscriptionServiceSettings _settings = new()
    {
        RequestBudget = TimeSpan.FromSeconds(20),
        ReconcileBudget = TimeSpan.FromSeconds(2),
        ClaimAbandonedAfter = TimeSpan.FromSeconds(45),
        SettlementWait = TimeSpan.FromSeconds(5),
        SettlementPollInterval = TimeSpan.FromMilliseconds(10),
    };

    /// <summary>A service the way one HTTP request gets it: its own DbContext, the shared provider.</summary>
    private SubscriptionService NewService() => new(
        _gateway,
        new EfBillingClaimStore(new CatalogContext(_dbOptions)),
        Substitute.For<IAppLogger<SubscriptionService>>(),
        _settings,
        _time);

    private async Task<BillingClaim?> StoredClaimAsync(string reference)
    {
        using var db = new CatalogContext(_dbOptions);
        return await db.BillingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Reference == reference);
    }

    private static BillingProviderException ConnectionLost() =>
        new(BillingFailureKind.Unavailable, "The billing provider could not be reached.", outcomeUnknown: true);

    private static BillingProviderException Rejected(params string[] details) =>
        new(BillingFailureKind.Rejected, "The billing provider rejected the request.", 422, details);

    [Fact]
    public async Task CreatesTheCustomerThenTheSubscription()
    {
        var result = await NewService().SubscribeAsync(Shopper, "plan-a", CancellationToken.None);

        Assert.Equal(SubscribeOutcome.Created, result.Outcome);
        Assert.Equal("plan-a", result.Subscription!.PlanHandle);
        Assert.Equal("active", result.Subscription.State);

        var customer = Assert.Single(_gateway.CreateCustomerCalls);
        Assert.Equal(CustomerReference, customer.Reference);
        Assert.Equal("shopper@example.com", customer.Email);
        Assert.Equal("shopper", customer.FirstName);
        Assert.False(string.IsNullOrWhiteSpace(customer.LastName));

        var subscription = Assert.Single(_gateway.CreateSubscriptionCalls);
        Assert.Equal(PlanASubscriptionReference, subscription.Reference);
        Assert.Equal(CustomerReference, subscription.CustomerReference);
        Assert.Equal("plan-a", subscription.PlanHandle);

        Assert.Equal(BillingClaimState.Completed, (await StoredClaimAsync(CustomerReference))!.State);
        var claim = await StoredClaimAsync(PlanASubscriptionReference);
        Assert.Equal(BillingClaimState.Completed, claim!.State);
        Assert.Equal(result.Subscription.Id, claim.ProviderId);
    }

    [Fact]
    public async Task ReferencesCarryNoPersonalDataAndAreStableAcrossCasing()
    {
        Assert.DoesNotContain("shopper", CustomerReference);
        Assert.DoesNotContain("@", CustomerReference);
        Assert.Equal(CustomerReference, BillingReferences.ForCustomer("  SHOPPER@example.COM "));
        Assert.NotEqual(PlanASubscriptionReference, BillingReferences.ForSubscription(CustomerReference, "plan-b"));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task APlanThatNeedsNoPaymentMethodIsBilledByInvoice()
    {
        await NewService().SubscribeAsync(Shopper, "plan-a", CancellationToken.None);
        await NewService().SubscribeAsync(Shopper, "plan-card", CancellationToken.None);

        Assert.True(_gateway.CreateSubscriptionCalls.Single(c => c.PlanHandle == "plan-a").CollectByInvoice);
        Assert.False(_gateway.CreateSubscriptionCalls.Single(c => c.PlanHandle == "plan-card").CollectByInvoice);
    }

    [Fact]
    public async Task SubscribingAgainReturnsTheExistingSubscriptionWithoutWriting()
    {
        var first = await NewService().SubscribeAsync(Shopper, "plan-a", CancellationToken.None);

        var second = await NewService().SubscribeAsync(Shopper, "plan-a", CancellationToken.None);

        Assert.Equal(SubscribeOutcome.AlreadySubscribed, second.Outcome);
        Assert.Equal(first.Subscription!.Id, second.Subscription!.Id);
        Assert.Single(_gateway.CreateCustomerCalls);
        Assert.Single(_gateway.CreateSubscriptionCalls);
    }

    [Fact]
    public async Task ADifferentPlanIsASecondSubscriptionForTheSameCustomer()
    {
        await NewService().SubscribeAsync(Shopper, "plan-a", CancellationToken.None);

        var second = await NewService().SubscribeAsync(Shopper, "plan-b", CancellationToken.None);

        Assert.Equal(SubscribeOutcome.Created, second.Outcome);
        Assert.Single(_gateway.CreateCustomerCalls);
        Assert.Equal(2, _gateway.CreateSubscriptionCalls.Count);
    }

    [Fact]
    public async Task ConcurrentIdenticalRequestsCreateExactlyOneCustomerAndOneSubscription()
    {
        // The double-click, exaggerated: 12 requests at once, each with its own DbContext.
        _gateway.CreateDelay = TimeSpan.FromMilliseconds(150);

        var results = await Task.WhenAll(Enumerable.Range(0, 12)
            .Select(_ => Task.Run(() => NewService().SubscribeAsync(Shopper, "plan-a", CancellationToken.None))));

        Assert.Single(_gateway.CreateCustomerCalls);
        Assert.Single(_gateway.CreateSubscriptionCalls);
        Assert.Equal(1, results.Count(r => r.Outcome == SubscribeOutcome.Created));
        Assert.Equal(11, results.Count(r => r.Outcome == SubscribeOutcome.AlreadySubscribed));
        Assert.Single(results.Select(r => r.Subscription!.Id).Distinct());
    }

    [Fact]
    public async Task AnUnknownPlanIsRefusedBeforeAnythingIsClaimedOrWritten()
    {
        await Assert.ThrowsAsync<UnknownSubscriptionPlanException>(
            () => NewService().SubscribeAsync(Shopper, "not-offered", CancellationToken.None));

        Assert.Empty(_gateway.CreateCustomerCalls);
        Assert.Empty(_gateway.CreateSubscriptionCalls);
        Assert.Null(await StoredClaimAsync(CustomerReference));
    }

    [Fact]
    public async Task APlanMissingFromATruncatedCatalogIsNotReportedAsUnknown()
    {
        _gateway.CatalogTruncated = true;

        var ex = await Assert.ThrowsAsync<BillingProviderException>(
            () => NewService().SubscribeAsync(Shopper, "not-in-the-part-that-was-read", CancellationToken.None));

        Assert.Equal(BillingFailureKind.Unavailable, ex.Kind);
        Assert.Empty(_gateway.CreateCustomerCalls);
    }

    [Fact]
    public async Task RecordsTheProviderAlreadyHoldsAreAdoptedWhenTheClaimStoreIsEmpty()
    {
        // e.g. after a restart of the in-memory store: the provider is the system of record.
        _gateway.Customers[CustomerReference] = new BillingCustomer(77, CustomerReference);
        var existing = _gateway.AddSubscription(PlanASubscriptionReference, "plan-a");

        var result = await NewService().SubscribeAsync(Shopper, "plan-a", CancellationToken.None);

        Assert.Equal(SubscribeOutcome.AlreadySubscribed, result.Outcome);
        Assert.Equal(existing.Id, result.Subscription!.Id);
        Assert.Empty(_gateway.CreateCustomerCalls);
        Assert.Empty(_gateway.CreateSubscriptionCalls);
        Assert.Equal(77, (await StoredClaimAsync(CustomerReference))!.ProviderId);
    }

    [Fact]
    public async Task ALostConnectionOnCreateSubscriptionIsSettledByReReadingTheProvider()
    {
        // The write reached the provider, then the connection died before the reply.
        _gateway.FailCreateSubscriptionWith = ConnectionLost();
        _gateway.CreateSubscriptionLandsDespiteFailure = true;

        var result = await NewService().SubscribeAsync(Shopper, "plan-a", CancellationToken.None);

        Assert.Equal(SubscribeOutcome.Created, result.Outcome);
        Assert.NotNull(result.Subscription);
        Assert.Single(_gateway.CreateSubscriptionCalls);
        Assert.Equal(BillingClaimState.Completed, (await StoredClaimAsync(PlanASubscriptionReference))!.State);
    }

    [Fact]
    public async Task AnUnsettledCreateSubscriptionIsReportedPendingAndNeverSentTwice()
    {
        // Connection lost AND the re-read cannot confirm anything.
        _gateway.FailCreateSubscriptionWith = ConnectionLost();
        _gateway.FailFindSubscriptionWith = null;

        var first = await NewService().SubscribeAsync(Shopper, "plan-a", CancellationToken.None);

        Assert.Equal(SubscribeOutcome.Pending, first.Outcome);
        Assert.Null(first.Subscription);
        Assert.Equal(BillingClaimState.Unknown, (await StoredClaimAsync(PlanASubscriptionReference))!.State);

        // The shopper retries while the outcome is still unknown: the claim holds, nothing is resent.
        _gateway.FailCreateSubscriptionWith = null;
        var retry = await NewService().SubscribeAsync(Shopper, "plan-a", CancellationToken.None);
        Assert.Equal(SubscribeOutcome.Pending, retry.Outcome);
        Assert.Single(_gateway.CreateSubscriptionCalls);

        // The write turns out to have landed: the next request settles it from the provider.
        var landed = _gateway.AddSubscription(PlanASubscriptionReference, "plan-a");
        var settled = await NewService().SubscribeAsync(Shopper, "plan-a", CancellationToken.None);

        Assert.Equal(SubscribeOutcome.AlreadySubscribed, settled.Outcome);
        Assert.Equal(landed.Id, settled.Subscription!.Id);
        Assert.Single(_gateway.CreateSubscriptionCalls);
        Assert.Equal(BillingClaimState.Completed, (await StoredClaimAsync(PlanASubscriptionReference))!.State);
    }

    [Fact]
    public async Task AnAbandonedUnknownClaimIsTakenOverOnceTheProviderStillHasNothing()
    {
        _gateway.FailCreateSubscriptionWith = ConnectionLost();
        await NewService().SubscribeAsync(Shopper, "plan-a", CancellationToken.None);
        _gateway.FailCreateSubscriptionWith = null;

        _time.Advance(_settings.ClaimAbandonedAfter + TimeSpan.FromSeconds(1));
        var result = await NewService().SubscribeAsync(Shopper, "plan-a", CancellationToken.None);

        Assert.Equal(SubscribeOutcome.Created, result.Outcome);
        Assert.Equal(2, _gateway.CreateSubscriptionCalls.Count); // the first never landed; this is the take-over
        Assert.Single(_gateway.Subscriptions);
    }

    [Fact]
    public async Task ALostConnectionOnCreateCustomerIsSettledByReReadingTheProvider()
    {
        _gateway.FailCreateCustomerWith = ConnectionLost();
        _gateway.CreateCustomerLandsDespiteFailure = true;

        var result = await NewService().SubscribeAsync(Shopper, "plan-a", CancellationToken.None);

        Assert.Equal(SubscribeOutcome.Created, result.Outcome);
        Assert.Single(_gateway.CreateCustomerCalls);
        Assert.Equal(BillingClaimState.Completed, (await StoredClaimAsync(CustomerReference))!.State);
    }

    [Fact]
    public async Task AnUnsettledCreateCustomerLeavesTheSubscribePendingWithoutCreatingASubscription()
    {
        _gateway.FailCreateCustomerWith = ConnectionLost();

        var result = await NewService().SubscribeAsync(Shopper, "plan-a", CancellationToken.None);

        Assert.Equal(SubscribeOutcome.Pending, result.Outcome);
        Assert.Empty(_gateway.CreateSubscriptionCalls);
        Assert.Equal(BillingClaimState.Unknown, (await StoredClaimAsync(CustomerReference))!.State);
    }

    [Fact]
    public async Task ARejectedSubscriptionReleasesItsClaimSoTheShopperCanTryAgain()
    {
        _gateway.FailCreateSubscriptionWith = Rejected("Payment profile: cannot be blank.");

        var ex = await Assert.ThrowsAsync<BillingProviderException>(
            () => NewService().SubscribeAsync(Shopper, "plan-a", CancellationToken.None));

        Assert.Equal(BillingFailureKind.Rejected, ex.Kind);
        Assert.Equal(new[] { "Payment profile: cannot be blank." }, ex.Details);
        Assert.Null(await StoredClaimAsync(PlanASubscriptionReference));

        _gateway.FailCreateSubscriptionWith = null;
        var retry = await NewService().SubscribeAsync(Shopper, "plan-a", CancellationToken.None);
        Assert.Equal(SubscribeOutcome.Created, retry.Outcome);
    }

    [Fact]
    public async Task ARejectionForARecordThatAlreadyExistsIsAdoptedInsteadOfReported()
    {
        // The provider refuses a duplicate reference with a free-text 422; the re-read tells the truth.
        _gateway.FailCreateCustomerWith = Rejected("Reference: must be unique");
        _gateway.CreateCustomerLandsDespiteFailure = true;

        var result = await NewService().SubscribeAsync(Shopper, "plan-a", CancellationToken.None);

        Assert.Equal(SubscribeOutcome.Created, result.Outcome);
        Assert.Equal(BillingClaimState.Completed, (await StoredClaimAsync(CustomerReference))!.State);
    }

    [Fact]
    public async Task AFailedLookupBeforeTheWriteReleasesTheClaimAndCreatesNothing()
    {
        _gateway.FailFindCustomerWith = new BillingProviderException(BillingFailureKind.Unavailable, "down");

        await Assert.ThrowsAsync<BillingProviderException>(
            () => NewService().SubscribeAsync(Shopper, "plan-a", CancellationToken.None));

        // "Could not read the answer" must not become "there is no customer": nothing was created.
        Assert.Empty(_gateway.CreateCustomerCalls);
        Assert.Null(await StoredClaimAsync(CustomerReference));
    }

    [Fact]
    public async Task ACompletedClaimWhoseSubscriptionTheProviderNoLongerHoldsIsRecreated()
    {
        await NewService().SubscribeAsync(Shopper, "plan-a", CancellationToken.None);
        _gateway.Subscriptions.Clear(); // e.g. the provider site was re-seeded

        var result = await NewService().SubscribeAsync(Shopper, "plan-a", CancellationToken.None);

        Assert.Equal(SubscribeOutcome.Created, result.Outcome);
        Assert.Equal(2, _gateway.CreateSubscriptionCalls.Count);
    }

    [Fact]
    public async Task ListsNoSubscriptionsForAShopperTheProviderDoesNotKnow()
    {
        var subscriptions = await NewService().ListSubscriptionsAsync(Shopper, CancellationToken.None);

        Assert.Empty(subscriptions);
        Assert.Empty(_gateway.CreateCustomerCalls);
    }

    [Fact]
    public async Task ListsSubscriptionsFromTheProviderEvenWhenTheClaimStoreIsEmpty()
    {
        _gateway.Customers[CustomerReference] = new BillingCustomer(77, CustomerReference);
        _gateway.AddSubscription(PlanASubscriptionReference, "plan-a");

        var subscriptions = await NewService().ListSubscriptionsAsync(Shopper, CancellationToken.None);

        Assert.Equal("plan-a", Assert.Single(subscriptions).PlanHandle);
    }

    [Fact]
    public async Task ListFallsBackToTheReferenceWhenTheRecordedCustomerIdIsStale()
    {
        await NewService().SubscribeAsync(Shopper, "plan-a", CancellationToken.None);
        // The provider re-seeded: same reference, new numeric id.
        _gateway.Customers[CustomerReference] = new BillingCustomer(424242, CustomerReference);

        var subscriptions = await NewService().ListSubscriptionsAsync(Shopper, CancellationToken.None);

        Assert.Single(subscriptions);
        Assert.Equal(424242, (await StoredClaimAsync(CustomerReference))!.ProviderId);
    }

    [Fact]
    public async Task TheRequestBudgetTurnsASlowProviderIntoATimeoutNotACancellation()
    {
        var gateway = Substitute.For<ISubscriptionBillingGateway>();
        gateway.ListPlansAsync(Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
            return new PlanCatalog(Array.Empty<SubscriptionPlan>(), false);
        });
        var service = new SubscriptionService(
            gateway,
            new EfBillingClaimStore(new CatalogContext(_dbOptions)),
            Substitute.For<IAppLogger<SubscriptionService>>(),
            new SubscriptionServiceSettings { RequestBudget = TimeSpan.FromMilliseconds(100) },
            _time);

        var ex = await Assert.ThrowsAsync<BillingProviderException>(() => service.ListPlansAsync(CancellationToken.None));

        Assert.Equal(BillingFailureKind.Timeout, ex.Kind);
    }

    [Fact]
    public async Task TheCallersOwnCancellationIsNotTranslated()
    {
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        var gateway = Substitute.For<ISubscriptionBillingGateway>();
        gateway.ListPlansAsync(Arg.Any<CancellationToken>()).Returns<Task<PlanCatalog>>(call =>
            Task.FromCanceled<PlanCatalog>(call.Arg<CancellationToken>()));
        var service = new SubscriptionService(
            gateway,
            new EfBillingClaimStore(new CatalogContext(_dbOptions)),
            Substitute.For<IAppLogger<SubscriptionService>>(),
            _settings,
            _time);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ListPlansAsync(caller.Token));
    }
}
