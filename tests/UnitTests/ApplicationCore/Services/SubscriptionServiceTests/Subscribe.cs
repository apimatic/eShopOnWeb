using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private const string BuyerId = "Shopper@Example.com";
    private const string Reference = "eshop-buyer-shopper@example.com";

    private readonly FakeBillingGateway _gateway = new();
    private readonly SubscriptionRequestCoordinator _coordinator = new();
    private readonly IAppLogger<SubscriptionService> _logger = Substitute.For<IAppLogger<SubscriptionService>>();
    private readonly Subscriber _subscriber = new(BuyerId, "shopper@example.com");

    // A second service sharing only the gateway stands in for another application instance.
    private SubscriptionService CreateService(SubscriptionRequestCoordinator? coordinator = null, TimeSpan? reconcileDelay = null) =>
        new(_gateway, coordinator ?? _coordinator, _logger,
            (_, cancellationToken) => reconcileDelay is { } delay ? Task.Delay(delay, cancellationToken) : Task.CompletedTask);

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForNewShopper()
    {
        var result = await CreateService().SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.Equal("pro", result.Subscription.PlanHandle);
        Assert.Equal("active", result.Subscription.State);
        Assert.Equal(29900, result.Subscription.PriceInCents);
        Assert.NotNull(result.Subscription.NextBillingAt);

        var customer = Assert.Single(_gateway.Customers);
        Assert.Equal(Reference, customer.Reference);
        Assert.Equal(customer.Id, Assert.Single(_gateway.Subscriptions).CustomerId);
    }

    [Fact]
    public async Task DerivesCustomerNameFromEmailWhenShopperHasNone()
    {
        await CreateService().SubscribeAsync(_subscriber, "pro");

        var created = Assert.Single(_gateway.CreateCustomerCalls);
        Assert.Equal("shopper", created.FirstName);
        Assert.Equal(SubscriptionService.PlaceholderLastName, created.LastName);
        Assert.Equal("shopper@example.com", created.Email);
    }

    [Fact]
    public async Task UsesProvidedCustomerName()
    {
        await CreateService().SubscribeAsync(_subscriber with { FirstName = " Ada ", LastName = "Lovelace" }, "pro");

        var created = Assert.Single(_gateway.CreateCustomerCalls);
        Assert.Equal("Ada", created.FirstName);
        Assert.Equal("Lovelace", created.LastName);
    }

    [Fact]
    public async Task ReusesExistingCustomer()
    {
        var customer = _gateway.AddCustomer(Reference);

        var result = await CreateService().SubscribeAsync(_subscriber, "pro");

        Assert.Empty(_gateway.CreateCustomerCalls);
        Assert.Equal(customer.Id, result.Subscription.CustomerId);
    }

    [Fact]
    public async Task ReturnsExistingSubscriptionWhenAlreadySubscribed()
    {
        var service = CreateService();
        var first = await service.SubscribeAsync(_subscriber, "pro");

        var second = await service.SubscribeAsync(_subscriber, "pro");

        Assert.True(first.Created);
        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_gateway.Customers);
        Assert.Single(_gateway.Subscriptions);
        Assert.Single(_gateway.CreateSubscriptionCalls);
    }

    [Fact]
    public async Task MatchesPlanHandleIgnoringCaseAndWhitespace()
    {
        var result = await CreateService().SubscribeAsync(_subscriber, "  PRO ");

        Assert.Equal("pro", Assert.Single(_gateway.CreateSubscriptionCalls).PlanHandle);
        Assert.True(result.Created);
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("trialing")]
    [InlineData("on_hold")]
    [InlineData("pending")]
    public async Task TreatsNonEndedSubscriptionAsAlreadySubscribed(string state)
    {
        var customer = _gateway.AddCustomer(Reference);
        var existing = _gateway.AddSubscription(customer.Id, "pro", state);

        var result = await CreateService().SubscribeAsync(_subscriber, "pro");

        Assert.False(result.Created);
        Assert.Equal(existing.Id, result.Subscription.Id);
        Assert.Empty(_gateway.CreateSubscriptionCalls);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    [InlineData("failed_to_create")]
    [InlineData("trial_ended")]
    public async Task CreatesNewSubscriptionWhenPreviousOneEnded(string state)
    {
        var customer = _gateway.AddCustomer(Reference);
        var ended = _gateway.AddSubscription(customer.Id, "pro", state);

        var result = await CreateService().SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.NotEqual(ended.Id, result.Subscription.Id);
    }

    [Fact]
    public async Task AllowsSubscribingToAnotherPlan()
    {
        var service = CreateService();
        await service.SubscribeAsync(_subscriber, "pro");

        var result = await service.SubscribeAsync(_subscriber, "basic");

        Assert.True(result.Created);
        Assert.Single(_gateway.Customers);
        Assert.Equal(2, _gateway.Subscriptions.Count);
    }

    [Fact]
    public async Task RejectsUnknownPlanWithoutTouchingBilling()
    {
        var ex = await Assert.ThrowsAsync<BillingException>(() => CreateService().SubscribeAsync(_subscriber, "enterprise"));

        Assert.Equal(BillingErrorKind.PlanNotFound, ex.Kind);
        Assert.Empty(_gateway.Customers);
        Assert.Empty(_gateway.CreateSubscriptionCalls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task RejectsMissingPlan(string planHandle)
    {
        var ex = await Assert.ThrowsAsync<BillingException>(() => CreateService().SubscribeAsync(_subscriber, planHandle));

        Assert.Equal(BillingErrorKind.InvalidRequest, ex.Kind);
    }

    [Fact]
    public async Task RejectsPlanThatRequiresPaymentMethodWithoutTouchingBilling()
    {
        var ex = await Assert.ThrowsAsync<BillingException>(() => CreateService().SubscribeAsync(_subscriber, "card-only"));

        Assert.Equal(BillingErrorKind.Rejected, ex.Kind);
        Assert.Empty(_gateway.Customers);
        Assert.Empty(_gateway.CreateSubscriptionCalls);
    }

    [Fact]
    public async Task DoubleClickCreatesExactlyOneCustomerAndSubscription()
    {
        _gateway.CreateSubscriptionDelay = TimeSpan.FromMilliseconds(50);
        var service = CreateService();

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => service.SubscribeAsync(_subscriber, "pro"))));

        Assert.Single(_gateway.Customers);
        Assert.Single(_gateway.Subscriptions);
        Assert.Single(_gateway.CreateSubscriptionCalls);
        Assert.Single(results, r => r.Created);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
    }

    [Fact]
    public async Task DoubleClickAcrossInstancesCreatesExactlyOneCustomerAndSubscription()
    {
        // The losers are refused as duplicates by the billing system and then wait for the winner's subscription.
        _gateway.CreateSubscriptionDelay = TimeSpan.FromMilliseconds(30);
        var instances = Enumerable.Range(0, 4)
            .Select(_ => CreateService(new SubscriptionRequestCoordinator(), reconcileDelay: TimeSpan.FromMilliseconds(100)))
            .ToList();

        var results = await Task.WhenAll(instances.Select(s => Task.Run(() => s.SubscribeAsync(_subscriber, "pro"))));

        Assert.Single(_gateway.Customers);
        Assert.Single(_gateway.Subscriptions);
        Assert.Single(results, r => r.Created);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
    }

    [Fact]
    public async Task UsesExistingCustomerWhenCreationLosesRace()
    {
        BillingCustomer? winner = null;
        _gateway.BeforeCreateCustomer = c => winner ??= _gateway.AddCustomer(c.Reference);

        var result = await CreateService().SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.Equal(winner!.Id, result.Subscription.CustomerId);
        Assert.Single(_gateway.Customers);
    }

    [Fact]
    public async Task RethrowsCustomerRejectionWhenNoCustomerExists()
    {
        _gateway.BeforeCreateCustomer = _ => throw new BillingException(BillingErrorKind.Rejected, "Email address: is invalid.");

        var ex = await Assert.ThrowsAsync<BillingException>(() => CreateService().SubscribeAsync(_subscriber, "pro"));

        Assert.Equal(BillingErrorKind.Rejected, ex.Kind);
        Assert.Empty(_gateway.CreateSubscriptionCalls);
    }

    [Fact]
    public async Task ReturnsSubscriptionCreatedByConcurrentDuplicateSubmission()
    {
        // Another instance's identical request reaches the billing system between our check and our create.
        var customer = _gateway.AddCustomer(Reference);
        PlanSubscription? theirs = null;
        _gateway.BeforeCreateSubscription = () =>
        {
            _gateway.BeforeCreateSubscription = null;
            theirs = _gateway.AddSubscription(customer.Id, "pro");
            throw new BillingException(BillingErrorKind.DuplicateSubmission, "DuplicatePrevention::DuplicateSubmissionError");
        };

        var result = await CreateService().SubscribeAsync(_subscriber, "pro");

        Assert.False(result.Created);
        Assert.Equal(theirs!.Id, result.Subscription.Id);
        Assert.Single(_gateway.Subscriptions);
    }

    [Fact]
    public async Task WaitsForConcurrentlyCreatedSubscriptionToLeavePendingState()
    {
        var customer = _gateway.AddCustomer(Reference);
        var lists = 0;
        var gateway = Substitute.For<ISubscriptionBillingGateway>();
        gateway.ListPlansAsync(default).ReturnsForAnyArgs(_gateway.Plans);
        gateway.FindCustomerByReferenceAsync(Reference, default).ReturnsForAnyArgs(customer);
        gateway.CreateSubscriptionAsync(default, default!, default!, default)
            .ReturnsForAnyArgs(Task.FromException<PlanSubscription>(new BillingException(BillingErrorKind.DuplicateSubmission, "duplicate")));
        gateway.ListCustomerSubscriptionsAsync(default, default).ReturnsForAnyArgs(_ =>
        {
            // 1st read: nothing yet. 2nd read: being created. 3rd read: settled.
            lists++;
            IReadOnlyList<PlanSubscription> subscriptions = lists switch
            {
                1 => Array.Empty<PlanSubscription>(),
                2 => new[] { Subscription(customer.Id, "pending") },
                _ => new[] { Subscription(customer.Id, "active") }
            };
            return subscriptions;
        });
        var service = new SubscriptionService(gateway, _coordinator, _logger, (_, _) => Task.CompletedTask);

        var result = await service.SubscribeAsync(_subscriber, "pro");

        Assert.False(result.Created);
        Assert.Equal("active", result.Subscription.State);
        Assert.Equal(3, lists);

        static PlanSubscription Subscription(long customerId, string state) =>
            new() { Id = 77, State = state, CustomerId = customerId, PlanId = 1, PlanHandle = "pro", PriceInCents = 29900 };
    }

    [Fact]
    public async Task ReportsConflictWhenDuplicateSubmissionProducedNoSubscriptionThenRecoversOnRetry()
    {
        // An earlier identical submission consumed the token without creating anything (the billing system refused it).
        var customer = _gateway.AddCustomer(Reference);
        var service = CreateService();
        _gateway.BeforeCreateSubscription = () => throw new BillingException(BillingErrorKind.Rejected, "Site data clearing is in progress. Please try later.");
        var rejected = await Assert.ThrowsAsync<BillingException>(() => service.SubscribeAsync(_subscriber, "pro"));
        Assert.Equal(BillingErrorKind.Rejected, rejected.Kind);
        _gateway.BeforeCreateSubscription = null;

        // A different instance does not know that token is spent: it is told to come back...
        var otherInstance = CreateService(new SubscriptionRequestCoordinator());
        var conflict = await Assert.ThrowsAsync<BillingException>(() => otherInstance.SubscribeAsync(_subscriber, "pro"));
        Assert.Equal(BillingErrorKind.Conflict, conflict.Kind);
        Assert.NotNull(conflict.RetryAfter);

        // ...and its next attempt goes through instead of being locked out for the token's lifetime.
        var result = await otherInstance.SubscribeAsync(_subscriber, "pro");
        Assert.True(result.Created);
        Assert.Equal(customer.Id, result.Subscription.CustomerId);
        Assert.Single(_gateway.Subscriptions);
    }

    [Fact]
    public async Task RetryAfterRejectionUsesFreshUniquenessToken()
    {
        var service = CreateService();
        _gateway.BeforeCreateSubscription = () => throw new BillingException(BillingErrorKind.Rejected, "nope");
        await Assert.ThrowsAsync<BillingException>(() => service.SubscribeAsync(_subscriber, "pro"));
        _gateway.BeforeCreateSubscription = null;

        var result = await service.SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.Equal(2, _gateway.CreateSubscriptionCalls.Select(c => c.Token).Distinct().Count());
    }

    [Theory]
    [InlineData(BillingErrorKind.Timeout)]
    [InlineData(BillingErrorKind.Unavailable)]
    public async Task TreatsUnknownOutcomeAsCreatedWhenSubscriptionExists(BillingErrorKind kind)
    {
        // The billing system created the subscription but its answer never arrived.
        _gateway.AfterCreateSubscription = () => throw new BillingException(kind, "no answer");

        var result = await CreateService().SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.Equal(Assert.Single(_gateway.Subscriptions).Id, result.Subscription.Id);
    }

    [Fact]
    public async Task RethrowsUnknownOutcomeWhenNothingWasCreatedAndRetryReusesToken()
    {
        var service = CreateService();
        _gateway.BeforeCreateSubscription = () => throw new BillingException(BillingErrorKind.Timeout, "no answer");

        var ex = await Assert.ThrowsAsync<BillingException>(() => service.SubscribeAsync(_subscriber, "pro"));
        Assert.Equal(BillingErrorKind.Timeout, ex.Kind);
        Assert.Empty(_gateway.Subscriptions);

        // The retry must present the same token, so that if the first call does land late the billing system
        // refuses the second instead of creating a duplicate.
        await Assert.ThrowsAsync<BillingException>(() => service.SubscribeAsync(_subscriber, "pro"));
        Assert.Single(_gateway.CreateSubscriptionCalls.Select(c => c.Token).Distinct());
    }

    [Fact]
    public async Task UsesNewUniquenessTokenOnceSubscriptionHistoryChanges()
    {
        var service = CreateService();
        var first = await service.SubscribeAsync(_subscriber, "pro");
        var index = _gateway.Subscriptions.FindIndex(s => s.Id == first.Subscription.Id);
        _gateway.Subscriptions[index] = first.Subscription with { State = "canceled" };

        var second = await service.SubscribeAsync(_subscriber, "pro");

        Assert.True(second.Created);
        Assert.Equal(2, _gateway.CreateSubscriptionCalls.Select(c => c.Token).Distinct().Count());
    }

    [Fact]
    public async Task UniquenessTokenIsScopedToCustomerAndPlan()
    {
        var service = CreateService();
        await service.SubscribeAsync(_subscriber, "pro");
        await service.SubscribeAsync(new Subscriber("other@example.com", "other@example.com"), "pro");
        await service.SubscribeAsync(new Subscriber("third@example.com", "third@example.com"), "basic");

        Assert.Equal(3, _gateway.CreateSubscriptionCalls.Select(c => c.Token).Distinct().Count());
        Assert.All(_gateway.CreateSubscriptionCalls, c => Assert.Matches("^[0-9a-f]{64}$", c.Token));
    }
}
