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
    private readonly IBillingGateway _billing = Substitute.For<IBillingGateway>();
    private readonly IAppLogger<SubscriptionService> _logger = Substitute.For<IAppLogger<SubscriptionService>>();
    private readonly Subscriber _subscriber = new("shopper@example.com", "shopper@example.com", "shopper", "Shopper");
    private readonly BillingCustomer _customer = new(7, "shopper@example.com");

    public Subscribe()
    {
        _billing.ListPlansAsync(default).ReturnsForAnyArgs(new[] { Plan("pro"), Plan("basic"), Plan("card", requiresPayment: true) });
        _billing.ListSubscriptionsAsync(default, default).ReturnsForAnyArgs(Array.Empty<CustomerSubscription>());
        _billing.CreateSubscriptionAsync(default, default!, default!, default).ReturnsForAnyArgs(Subscription("pro"));
    }

    private SubscriptionService Service() => new(_billing, _logger, TimeProvider.System);

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForNewSubscriber()
    {
        _billing.CreateCustomerAsync(_subscriber, default).ReturnsForAnyArgs(_customer);

        var result = await Service().SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        await _billing.Received(1).CreateCustomerAsync(_subscriber, Arg.Any<CancellationToken>());
        await _billing.Received(1).CreateSubscriptionAsync(7, "pro", Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("active")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("some_future_state")]
    public async Task ReturnsTheExistingSubscriptionInsteadOfCreatingAnother(string state)
    {
        HasCustomer();
        _billing.ListSubscriptionsAsync(7, default).ReturnsForAnyArgs(new[] { Subscription("pro", state) });

        var result = await Service().SubscribeAsync(_subscriber, "pro");

        Assert.False(result.Created);
        await _billing.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default);
        await _billing.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!, default);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    public async Task AllowsSubscribingAgainAfterTheSubscriptionEnded(string state)
    {
        HasCustomer();
        _billing.ListSubscriptionsAsync(7, default).ReturnsForAnyArgs(new[] { Subscription("pro", state) });

        var result = await Service().SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
    }

    [Fact]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        BillingCustomer? customer = null;
        var subscriptions = new List<CustomerSubscription>();
        _billing.FindCustomerAsync(default!, default).ReturnsForAnyArgs(_ => customer);
        _billing.CreateCustomerAsync(default!, default).ReturnsForAnyArgs(async _ =>
        {
            await Task.Delay(20);
            return customer = _customer;
        });
        _billing.ListSubscriptionsAsync(default, default).ReturnsForAnyArgs(_ => subscriptions.ToArray());
        _billing.CreateSubscriptionAsync(default, default!, default!, default).ReturnsForAnyArgs(async _ =>
        {
            await Task.Delay(20);
            subscriptions.Add(Subscription("pro"));
            return subscriptions[^1];
        });

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Service().SubscribeAsync(_subscriber, "pro")));

        Assert.Single(results, r => r.Created);
        await _billing.ReceivedWithAnyArgs(1).CreateCustomerAsync(default!, default);
        await _billing.ReceivedWithAnyArgs(1).CreateSubscriptionAsync(default, default!, default!, default);
    }

    [Fact]
    public async Task UsesTheCustomerCreatedByAnotherInstance()
    {
        _billing.FindCustomerAsync(default!, default).ReturnsForAnyArgs((BillingCustomer?)null, _customer);
        _billing.CreateCustomerAsync(default!, default)
            .ThrowsAsyncForAnyArgs(new BillingException(BillingError.Rejected, "Reference: must be unique"));

        var result = await Service().SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
    }

    [Theory]
    [InlineData(BillingError.Conflict)]
    [InlineData(BillingError.Unavailable)]
    public async Task FindsTheSubscriptionWhenTheOutcomeOfCreatingItWasUnclear(BillingError error)
    {
        HasCustomer();
        _billing.ListSubscriptionsAsync(default, default)
            .ReturnsForAnyArgs(Array.Empty<CustomerSubscription>(), new[] { Subscription("pro") });
        _billing.CreateSubscriptionAsync(default, default!, default!, default)
            .ThrowsAsyncForAnyArgs(new BillingException(error, "unclear"));

        var result = await Service().SubscribeAsync(_subscriber, "pro");

        Assert.False(result.Created);
        Assert.Equal("pro", result.Subscription.PlanHandle);
    }

    [Fact]
    public async Task ReportsTheFailureWhenNoSubscriptionAppeared()
    {
        HasCustomer();
        _billing.CreateSubscriptionAsync(default, default!, default!, default)
            .ThrowsAsyncForAnyArgs(new BillingException(BillingError.Unavailable, "down"));

        var ex = await Assert.ThrowsAsync<BillingException>(() => Service().SubscribeAsync(_subscriber, "pro"));

        Assert.Equal(BillingError.Unavailable, ex.Error);
        await _billing.ReceivedWithAnyArgs(1).CreateSubscriptionAsync(default, default!, default!, default);
    }

    [Theory]
    [InlineData("unknown", BillingError.PlanNotFound)]
    [InlineData("card", BillingError.Rejected)]
    public async Task RefusesPlansThatCannotBeBoughtWithoutTouchingTheCustomer(string handle, BillingError expected)
    {
        var ex = await Assert.ThrowsAsync<BillingException>(() => Service().SubscribeAsync(_subscriber, handle));

        Assert.Equal(expected, ex.Error);
        await _billing.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default);
    }

    private void HasCustomer() => _billing.FindCustomerAsync(default!, default).ReturnsForAnyArgs(_customer);

    private static SubscriptionPlan Plan(string handle, bool requiresPayment = false)
        => new(handle, handle, null, 1000, "USD", 1, "month", requiresPayment);

    private static CustomerSubscription Subscription(string plan, string state = "active")
        => new(1, plan, plan, 1000, "USD", 1, "month", state, null, null, null, false, "remittance");
}
