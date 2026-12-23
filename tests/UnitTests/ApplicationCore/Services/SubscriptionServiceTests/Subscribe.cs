using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private const string Reference = "demouser@microsoft.com";
    private static readonly Subscriber _subscriber = new(Reference, Reference);

    private readonly FakeBillingGateway _gateway = new();

    // A fixed clock keeps every attempt of a test inside one duplicate window.
    private static readonly DateTimeOffset _now = new(2026, 12, 23, 10, 0, 30, TimeSpan.Zero);
    private readonly TimeProvider _clock = new FixedTimeProvider(_now);

    private SubscriptionService CreateService(KeyedAsyncLock? locks = null, RejectedAttemptLedger? ledger = null)
    {
        return new SubscriptionService(_gateway, locks ?? new KeyedAsyncLock(), ledger ?? new RejectedAttemptLedger(),
            Substitute.For<IAppLogger<SubscriptionService>>(), _clock)
        {
            ReconcileDelays = new[] { TimeSpan.FromMilliseconds(30), TimeSpan.FromMilliseconds(60), TimeSpan.FromMilliseconds(120) }
        };
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForNewSubscriber()
    {
        var result = await CreateService().SubscribeAsync(_subscriber, "eshop-pro");

        Assert.True(result.Created);
        Assert.Equal("eshop-pro", result.Subscription.PlanHandle);
        Assert.Equal(SubscriptionStates.Active, result.Subscription.State);
        Assert.Equal(29900, result.Subscription.PriceInCents);
        Assert.NotNull(result.Subscription.NextBillingAt);
        Assert.Equal(1, _gateway.CustomerCount);
        Assert.Single(_gateway.AllSubscriptions);
    }

    [Fact]
    public async Task ReadsTheSubscriptionBackAfterCreatingIt()
    {
        await CreateService().SubscribeAsync(_subscriber, "eshop-pro");

        Assert.Equal(1, _gateway.CountCalls(nameof(IBillingGateway.GetSubscriptionAsync)));
    }

    [Fact]
    public async Task DerivesCustomerNameFromEmailWhenNoneGiven()
    {
        await CreateService().SubscribeAsync(_subscriber, "eshop-pro");

        var created = Assert.Single(_gateway.CustomersCreated);
        Assert.Equal(Reference, created.Reference);
        Assert.Equal(Reference, created.Email);
        Assert.Equal("demouser", created.FirstName);
        Assert.Equal(SubscriptionService.FallbackLastName, created.LastName);
    }

    [Fact]
    public async Task UsesProvidedCustomerName()
    {
        await CreateService().SubscribeAsync(new Subscriber(Reference, Reference, " Ada ", "Lovelace"), "eshop-pro");

        var created = Assert.Single(_gateway.CustomersCreated);
        Assert.Equal("Ada", created.FirstName);
        Assert.Equal("Lovelace", created.LastName);
    }

    [Fact]
    public async Task ReusesExistingCustomer()
    {
        _gateway.SeedCustomer(Reference);

        var result = await CreateService().SubscribeAsync(_subscriber, "eshop-pro");

        Assert.True(result.Created);
        Assert.Equal(1, _gateway.CustomerCount);
        Assert.Equal(0, _gateway.CountCalls(nameof(IBillingGateway.CreateCustomerAsync)));
    }

    [Fact]
    public async Task ReturnsExistingSubscriptionInsteadOfCreatingASecondOne()
    {
        var service = CreateService();
        var first = await service.SubscribeAsync(_subscriber, "eshop-pro");

        var second = await service.SubscribeAsync(_subscriber, "eshop-pro");

        Assert.True(first.Created);
        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_gateway.AllSubscriptions);
        Assert.Equal(1, _gateway.CountCalls(nameof(IBillingGateway.CreateSubscriptionAsync)));
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("trialing")]
    [InlineData("on_hold")]
    [InlineData("some_state_added_later")]
    public async Task TreatsEveryNonTerminalStateAsAlreadySubscribed(string state)
    {
        var customer = _gateway.SeedCustomer(Reference);
        var existing = _gateway.SeedSubscription(customer.Id, "eshop-pro", state);

        var result = await CreateService().SubscribeAsync(_subscriber, "eshop-pro");

        Assert.False(result.Created);
        Assert.Equal(existing.Id, result.Subscription.Id);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    [InlineData("trial_ended")]
    [InlineData("failed_to_create")]
    public async Task CreatesANewSubscriptionWhenThePreviousOneHasEnded(string state)
    {
        var customer = _gateway.SeedCustomer(Reference);
        var ended = _gateway.SeedSubscription(customer.Id, "eshop-pro", state);

        var result = await CreateService().SubscribeAsync(_subscriber, "eshop-pro");

        Assert.True(result.Created);
        Assert.NotEqual(ended.Id, result.Subscription.Id);
    }

    [Fact]
    public async Task AllowsSubscribingToADifferentPlan()
    {
        var service = CreateService();
        await service.SubscribeAsync(_subscriber, "eshop-pro");

        var result = await service.SubscribeAsync(_subscriber, "basic-plan");

        Assert.True(result.Created);
        Assert.Equal(1, _gateway.CustomerCount);
        Assert.Equal(2, _gateway.AllSubscriptions.Count);
    }

    [Fact]
    public async Task RejectsPlanOutsideTheCatalogWithoutTouchingTheCustomer()
    {
        var exception = await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(
            () => CreateService().SubscribeAsync(_subscriber, "not-a-plan"));

        Assert.Equal("not-a-plan", exception.PlanHandle);
        Assert.Equal(0, _gateway.CustomerCount);
        Assert.Equal(0, _gateway.CountCalls(nameof(IBillingGateway.FindCustomerByReferenceAsync)));
    }

    [Fact]
    public async Task PlanHandlesAreCaseSensitive()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(
            () => CreateService().SubscribeAsync(_subscriber, "ESHOP-PRO"));
    }

    [Fact]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        // A burst of clicks handled by one API instance.
        _gateway.WriteDelay = TimeSpan.FromMilliseconds(30);
        var service = CreateService();

        var results = await Task.WhenAll(Enumerable.Range(0, 12)
            .Select(_ => Task.Run(() => service.SubscribeAsync(_subscriber, "eshop-pro"))));

        Assert.Equal(1, _gateway.CustomerCount);
        Assert.Single(_gateway.AllSubscriptions);
        Assert.Equal(1, results.Count(r => r.Created));
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
    }

    [Fact]
    public async Task ConcurrentRequestsAcrossApiInstancesCreateOneCustomerAndOneSubscription()
    {
        // Two API instances share nothing but the billing system: each has its own lock table.
        _gateway.WriteDelay = TimeSpan.FromMilliseconds(60);
        var instanceA = CreateService(new KeyedAsyncLock(), new RejectedAttemptLedger());
        var instanceB = CreateService(new KeyedAsyncLock(), new RejectedAttemptLedger());

        var results = await Task.WhenAll(
            Task.Run(() => instanceA.SubscribeAsync(_subscriber, "eshop-pro")),
            Task.Run(() => instanceB.SubscribeAsync(_subscriber, "eshop-pro")));

        Assert.Equal(1, _gateway.CustomerCount);
        Assert.Single(_gateway.AllSubscriptions);
        Assert.Equal(results[0].Subscription.Id, results[1].Subscription.Id);
        Assert.True(results.Count(r => r.Created) <= 1);
    }

    [Fact]
    public async Task GivesUpInsteadOfQueueingForeverBehindAnEarlierRequestOfTheSameShopper()
    {
        var locks = new KeyedAsyncLock();
        var service = new SubscriptionService(_gateway, locks, new RejectedAttemptLedger(),
            Substitute.For<IAppLogger<SubscriptionService>>(), _clock)
        {
            LockTimeout = TimeSpan.FromMilliseconds(40)
        };

        using (await locks.AcquireAsync(Reference))
        {
            await Assert.ThrowsAsync<SubscriptionInProgressException>(() => service.SubscribeAsync(_subscriber, "eshop-pro"));
        }

        Assert.Equal(0, _gateway.CustomerCount);
        Assert.Equal(0, _gateway.CountCalls(nameof(IBillingGateway.CreateSubscriptionAsync)));
    }

    [Fact]
    public async Task AdoptsCustomerCreatedConcurrentlyByAnotherRequest()
    {
        // Our lookup misses, then another instance creates the customer just before we do.
        _gateway.OnCreateCustomer = _ =>
        {
            _gateway.OnCreateCustomer = null;
            _gateway.SeedCustomer(Reference);
            throw new BillingRejectedException(new[] { "Reference: must be unique - that value has been taken." });
        };

        var result = await CreateService().SubscribeAsync(_subscriber, "eshop-pro");

        Assert.True(result.Created);
        Assert.Equal(1, _gateway.CustomerCount);
    }

    [Fact]
    public async Task SurfacesCustomerRejectionWhenNoCustomerExistsAfterwards()
    {
        _gateway.OnCreateCustomer = _ => throw new BillingRejectedException(new[] { "Email address: is invalid." });

        var exception = await Assert.ThrowsAsync<BillingRejectedException>(
            () => CreateService().SubscribeAsync(_subscriber, "eshop-pro"));

        Assert.Contains("Email address: is invalid.", exception.Message);
        Assert.Empty(_gateway.AllSubscriptions);
    }

    [Fact]
    public async Task ReturnsTheWinnerWhenBillingSystemReportsADuplicateRequest()
    {
        // Another instance sent the identical request first; its subscription shows up while we reconcile.
        var customer = _gateway.SeedCustomer(Reference);
        BillingSubscription? winner = null;
        _gateway.BeforeCreateSubscription = (_, plan, _) =>
        {
            winner = _gateway.SeedSubscription(customer.Id, plan, SubscriptionStates.Active);
            throw new DuplicateBillingRequestException();
        };

        var result = await CreateService().SubscribeAsync(_subscriber, "eshop-pro");

        Assert.False(result.Created);
        Assert.Equal(winner!.Id, result.Subscription.Id);
        Assert.Single(_gateway.AllSubscriptions);
    }

    [Fact]
    public async Task WaitsForTheWinnersSubscriptionToLeaveItsTransientCreationState()
    {
        // The winner's subscription is visible but still "pending" when we first look.
        var customer = _gateway.SeedCustomer(Reference);
        BillingSubscription? winner = null;
        _gateway.BeforeCreateSubscription = (_, plan, _) =>
        {
            winner = _gateway.SeedSubscription(customer.Id, plan, SubscriptionStates.Pending);
            _ = Task.Delay(60).ContinueWith(_ => _gateway.SetState(winner.Id, SubscriptionStates.Active));
            throw new DuplicateBillingRequestException();
        };

        var result = await CreateService().SubscribeAsync(_subscriber, "eshop-pro");

        Assert.False(result.Created);
        Assert.Equal(winner!.Id, result.Subscription.Id);
        Assert.Equal(SubscriptionStates.Active, result.Subscription.State);
    }

    [Fact]
    public async Task ReportsInProgressWhenDuplicateRequestHasNotProducedASubscriptionYet()
    {
        _gateway.SeedCustomer(Reference);
        _gateway.BeforeCreateSubscription = (_, _, _) => throw new DuplicateBillingRequestException();

        var exception = await Assert.ThrowsAsync<SubscriptionInProgressException>(
            () => CreateService().SubscribeAsync(_subscriber, "eshop-pro"));

        Assert.Equal("eshop-pro", exception.PlanHandle);
        Assert.Empty(_gateway.AllSubscriptions);
        // It looked more than once before giving up, and never re-sent the create.
        Assert.True(_gateway.CountCalls(nameof(IBillingGateway.ListSubscriptionsAsync)) >= 3);
        Assert.Equal(1, _gateway.CountCalls(nameof(IBillingGateway.CreateSubscriptionAsync)));
    }

    [Fact]
    public async Task RecoversSubscriptionWhenCreateResponseIsLost()
    {
        // The billing system created the subscription but the response never arrived.
        _gateway.AfterCreateSubscription = _ => throw new BillingUnavailableException("timeout");

        var result = await CreateService().SubscribeAsync(_subscriber, "eshop-pro");

        Assert.True(result.Created);
        Assert.Equal(_gateway.AllSubscriptions.Single().Id, result.Subscription.Id);
    }

    [Fact]
    public async Task SurfacesUnavailabilityWhenNothingWasCreated()
    {
        _gateway.BeforeCreateSubscription = (_, _, _) => throw new BillingUnavailableException("down", TimeSpan.FromSeconds(30));

        var exception = await Assert.ThrowsAsync<BillingUnavailableException>(
            () => CreateService().SubscribeAsync(_subscriber, "eshop-pro"));

        Assert.Equal(TimeSpan.FromSeconds(30), exception.RetryAfter);
        Assert.Empty(_gateway.AllSubscriptions);
    }

    [Fact]
    public async Task RetryAfterALostResponseReturnsTheSubscriptionThatWasCreated()
    {
        var service = CreateService();
        _gateway.AfterCreateSubscription = _ => throw new BillingUnavailableException("timeout");
        var first = await service.SubscribeAsync(_subscriber, "eshop-pro");
        _gateway.AfterCreateSubscription = null;

        var retry = await service.SubscribeAsync(_subscriber, "eshop-pro");

        Assert.False(retry.Created);
        Assert.Equal(first.Subscription.Id, retry.Subscription.Id);
        Assert.Single(_gateway.AllSubscriptions);
    }

    [Fact]
    public async Task RotatesTheDuplicateTokenAfterADefinitiveRejection()
    {
        // The billing system consumes the token even when it rejects the request; the retry must
        // be evaluated on its own merits instead of bouncing off as a duplicate.
        var service = CreateService();
        _gateway.BeforeCreateSubscription = (_, _, _) => throw new BillingRejectedException(new[] { "Payment profile: cannot be blank." });
        await Assert.ThrowsAsync<BillingRejectedException>(() => service.SubscribeAsync(_subscriber, "eshop-pro"));
        _gateway.BeforeCreateSubscription = null;

        var retry = await service.SubscribeAsync(_subscriber, "eshop-pro");

        Assert.True(retry.Created);
        Assert.Equal(2, _gateway.TokensReceived.Count);
        Assert.NotEqual(_gateway.TokensReceived[0], _gateway.TokensReceived[1]);
    }

    [Fact]
    public async Task UsesAFreshTokenWhenResubscribingAfterACancellation()
    {
        var customer = _gateway.SeedCustomer(Reference);
        _gateway.SeedSubscription(customer.Id, "eshop-pro", SubscriptionStates.Canceled);
        string KeyFor(int existingSubscriptions) => SubscriptionService.BuildIdempotencyKey(
            SubscriptionService.BuildAttemptKey(customer.Id, "eshop-pro", existingSubscriptions, _now), 0);

        await CreateService().SubscribeAsync(_subscriber, "eshop-pro");

        var sent = Assert.Single(_gateway.TokensReceived);
        Assert.Equal(KeyFor(existingSubscriptions: 1), sent);
        Assert.NotEqual(KeyFor(existingSubscriptions: 0), sent);
    }

    [Fact]
    public void IdempotencyKeyIsDeterministicWithinAWindowAndSpecificToTheAttempt()
    {
        var now = new DateTimeOffset(2026, 12, 23, 10, 0, 30, TimeSpan.Zero);
        string Key(string customer, string plan, int count, DateTimeOffset at, int rejections = 0) =>
            SubscriptionService.BuildIdempotencyKey(SubscriptionService.BuildAttemptKey(customer, plan, count, at), rejections);

        var key = Key("42", "eshop-pro", 0, now);

        Assert.Equal(64, key.Length);
        Assert.Equal(key, Key("42", "eshop-pro", 0, now.AddSeconds(20)));
        Assert.NotEqual(key, Key("43", "eshop-pro", 0, now));
        Assert.NotEqual(key, Key("42", "basic-plan", 0, now));
        Assert.NotEqual(key, Key("42", "eshop-pro", 1, now));
        Assert.NotEqual(key, Key("42", "eshop-pro", 0, now, rejections: 1));
        Assert.NotEqual(key, Key("42", "eshop-pro", 0, now + SubscriptionService.DuplicateWindow));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task RequiresAPlanHandle(string? planHandle)
    {
        await Assert.ThrowsAnyAsync<ArgumentException>(() => CreateService().SubscribeAsync(_subscriber, planHandle!));
    }
}
