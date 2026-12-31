using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private const string PlanHandle = "plan-a";
    private const string CustomerRef = "eshop:shopper@example.com";

    private readonly Subscriber _subscriber = new("Shopper@Example.com", "shopper@example.com");
    private readonly IBillingGateway _billing = Substitute.For<IBillingGateway>();
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _service = new SubscriptionService(_billing, new KeyedAsyncLock(),
            Substitute.For<IAppLogger<SubscriptionService>>());

        GivenPlan(requiresPaymentMethod: false);
        _billing.FindCustomerAsync(CustomerRef, Arg.Any<CancellationToken>())
            .Returns(new BillingCustomer(7, CustomerRef));
        GivenSubscriptions();
        _billing.CreateSubscriptionAsync(Arg.Any<NewSubscription>(), Arg.Any<CancellationToken>())
            .Returns(call => Subscription(100, reference: call.Arg<NewSubscription>().Reference));
    }

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForNewShopper()
    {
        _billing.FindCustomerAsync(CustomerRef, Arg.Any<CancellationToken>()).Returns((BillingCustomer?)null);
        _billing.CreateCustomerAsync(Arg.Any<NewBillingCustomer>(), Arg.Any<CancellationToken>())
            .Returns(new BillingCustomer(7, CustomerRef));

        var result = await _service.SubscribeAsync(_subscriber, PlanHandle);

        Assert.True(result.Created);
        await _billing.Received(1).CreateCustomerAsync(
            new NewBillingCustomer(CustomerRef, "shopper", "eShopOnWeb", "shopper@example.com"),
            Arg.Any<CancellationToken>());
        await _billing.Received(1).CreateSubscriptionAsync(
            new NewSubscription(CustomerRef, PlanHandle, $"{CustomerRef}:{PlanHandle}:1"),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("active")]
    [InlineData("trialing")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    public async Task ReturnsExistingSubscriptionThatHasNotEnded(string state)
    {
        GivenSubscriptions(Subscription(5, state));

        var result = await _service.SubscribeAsync(_subscriber, PlanHandle);

        Assert.False(result.Created);
        Assert.Equal(5, result.Subscription.Id);
        await _billing.DidNotReceive().CreateSubscriptionAsync(Arg.Any<NewSubscription>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    public async Task SubscribesAgainAfterAnEndedSubscription(string state)
    {
        GivenSubscriptions(Subscription(5, state));

        var result = await _service.SubscribeAsync(_subscriber, PlanHandle);

        Assert.True(result.Created);
        Assert.Equal($"{CustomerRef}:{PlanHandle}:2", result.Subscription.Reference);
    }

    [Fact]
    public async Task ReturnsTheWinnersSubscriptionWhenTheReferenceIsTaken()
    {
        var reference = $"{CustomerRef}:{PlanHandle}:1";
        _billing.CreateSubscriptionAsync(Arg.Any<NewSubscription>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new DuplicateBillingReferenceException(new[] { "Reference: taken" }));
        _billing.FindSubscriptionAsync(reference, Arg.Any<CancellationToken>())
            .Returns(Subscription(9, reference: reference));

        var result = await _service.SubscribeAsync(_subscriber, PlanHandle);

        Assert.False(result.Created);
        Assert.Equal(9, result.Subscription.Id);
    }

    [Fact]
    public async Task RecoversWhenTheResponseToACreateIsLost()
    {
        var reference = $"{CustomerRef}:{PlanHandle}:1";
        _billing.CreateSubscriptionAsync(Arg.Any<NewSubscription>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new BillingUnavailableException("timeout"));
        _billing.FindSubscriptionAsync(reference, Arg.Any<CancellationToken>())
            .Returns(Subscription(9, reference: reference));

        var result = await _service.SubscribeAsync(_subscriber, PlanHandle);

        Assert.True(result.Created);
        Assert.Equal(9, result.Subscription.Id);
    }

    [Fact]
    public async Task ReportsTheFailureWhenNothingWasCreated()
    {
        _billing.CreateSubscriptionAsync(Arg.Any<NewSubscription>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new BillingUnavailableException("timeout"));

        await Assert.ThrowsAsync<BillingUnavailableException>(() => _service.SubscribeAsync(_subscriber, PlanHandle));
    }

    [Fact]
    public async Task RejectsUnknownPlanWithoutTouchingCustomers()
    {
        await Assert.ThrowsAsync<PlanNotFoundException>(() => _service.SubscribeAsync(_subscriber, "nope"));

        await _billing.DidNotReceive().FindCustomerAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RejectsPlanThatNeedsAPaymentMethod()
    {
        GivenPlan(requiresPaymentMethod: true);

        await Assert.ThrowsAsync<PaymentMethodRequiredException>(
            () => _service.SubscribeAsync(_subscriber, PlanHandle));

        await _billing.DidNotReceive().CreateSubscriptionAsync(Arg.Any<NewSubscription>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ConcurrentRequestsCreateOneSubscription()
    {
        var store = new List<CustomerSubscription>();
        _billing.ListSubscriptionsAsync(7, Arg.Any<CancellationToken>())
            .Returns(_ => (IReadOnlyList<CustomerSubscription>)store.ToList());
        _billing.CreateSubscriptionAsync(Arg.Any<NewSubscription>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await Task.Delay(20);
                var created = Subscription(100 + store.Count);
                store.Add(created);
                return created;
            });

        var results = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(_ => _service.SubscribeAsync(_subscriber, PlanHandle)));

        Assert.Single(store);
        Assert.Single(results, r => r.Created);
    }

    private void GivenPlan(bool requiresPaymentMethod) =>
        _billing.ListPlansAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            new SubscriptionPlan(PlanHandle, "Plan A", null, 1000, 1, "month", null, null, null, requiresPaymentMethod)
        });

    private void GivenSubscriptions(params CustomerSubscription[] subscriptions) =>
        _billing.ListSubscriptionsAsync(7, Arg.Any<CancellationToken>()).Returns(subscriptions);

    private static CustomerSubscription Subscription(long id, string state = "active", string? reference = null) =>
        new(id, reference, state, PlanHandle, "Plan A", 1000, "USD", 1, "month",
            null, null, null, false, "remittance");
}
