using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class SubscribeTests
{
    private readonly IBillingGateway _billing = Substitute.For<IBillingGateway>();
    private readonly List<CustomerSubscription> _subscriptions = new();
    private readonly Subscriber _subscriber = new("shopper@example.com", "shopper@example.com", "shopper", "eShopOnWeb");
    private readonly SubscriptionPlan _plan = new("pro", "Pro", null, 29900, 1, "month", false);
    private BillingCustomer? _customer;

    public SubscribeTests()
    {
        _billing.ListPlansAsync(Arg.Any<CancellationToken>()).Returns(new[] { _plan });
        _billing.FindCustomerAsync(_subscriber.Reference, Arg.Any<CancellationToken>()).Returns(_ => _customer);
        _billing.CreateCustomerAsync(_subscriber, Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            await Task.Delay(10);
            return _customer = new BillingCustomer(7, _subscriber.Reference);
        });
        _billing.ListSubscriptionsAsync(7, Arg.Any<CancellationToken>()).Returns(_ => _subscriptions.ToList());
        _billing.CreateSubscriptionAsync(7, _plan, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await Task.Delay(10);
            var subscription = Subscription(_subscriptions.Count + 1, "active", call.ArgAt<string>(2));
            _subscriptions.Add(subscription);
            return subscription;
        });
    }

    private static CustomerSubscription Subscription(int id, string state, string? reference, int customerId = 7) =>
        new(id, customerId, reference, state, "pro", "Pro", 29900, "USD", 1, "month", null, null, null);

    private SubscriptionService Service() => new(_billing);

    [Fact]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => Service().SubscribeAsync(_subscriber, "pro")));

        Assert.Single(results, r => r.Created);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
        await _billing.Received(1).CreateCustomerAsync(Arg.Any<Subscriber>(), Arg.Any<CancellationToken>());
        await _billing.Received(1).CreateSubscriptionAsync(7, _plan, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    public async Task CreatesANewSubscriptionWithTheNextReferenceAfterOneEnded(string state)
    {
        _customer = new BillingCustomer(7, _subscriber.Reference);
        _subscriptions.Add(Subscription(1, state, "shopper@example.com|pro|0"));

        var result = await Service().SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.Equal("shopper@example.com|pro|1", result.Subscription.Reference);
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("a_state_added_later")]
    public async Task ReturnsTheExistingSubscriptionWhileItIsOngoing(string state)
    {
        _customer = new BillingCustomer(7, _subscriber.Reference);
        _subscriptions.Add(Subscription(1, state, reference: null));

        var result = await Service().SubscribeAsync(_subscriber, "PRO");

        Assert.False(result.Created);
        Assert.Equal(1, result.Subscription.Id);
    }

    [Fact]
    public async Task UsesTheCustomerCreatedElsewhereWhenTheReferenceIsTaken()
    {
        _billing.CreateCustomerAsync(_subscriber, Arg.Any<CancellationToken>()).Returns<BillingCustomer>(_ =>
        {
            _customer = new BillingCustomer(7, _subscriber.Reference);
            throw new BillingException(BillingErrorKind.Rejected, "taken");
        });

        var result = await Service().SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
    }

    [Theory]
    [InlineData(BillingErrorKind.Rejected, false)]
    [InlineData(BillingErrorKind.Unavailable, true)]
    public async Task ReconcilesAFailedCreateByReference(BillingErrorKind kind, bool created)
    {
        _billing.CreateSubscriptionAsync(7, _plan, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new BillingException(kind, "failed"));
        _billing.FindSubscriptionAsync("shopper@example.com|pro|0", Arg.Any<CancellationToken>())
            .Returns(Subscription(42, "active", "shopper@example.com|pro|0"));

        var result = await Service().SubscribeAsync(_subscriber, "pro");

        Assert.Equal(42, result.Subscription.Id);
        Assert.Equal(created, result.Created);
    }

    [Fact]
    public async Task PassesOnARefusalWhenNoSubscriptionHoldsTheReference()
    {
        _billing.CreateSubscriptionAsync(7, _plan, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new BillingException(BillingErrorKind.Rejected, "card required"));

        var exception = await Assert.ThrowsAsync<BillingException>(() => Service().SubscribeAsync(_subscriber, "pro"));

        Assert.Equal("card required", exception.Message);
    }

    [Fact]
    public async Task RejectsAPlanOutsideTheCatalogWithoutTouchingTheCustomer()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => Service().SubscribeAsync(_subscriber, "other"));

        await _billing.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default);
    }
}
