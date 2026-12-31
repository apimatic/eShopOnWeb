using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class SubscribeTests
{
    private readonly FakeBillingGateway _billing = new();
    private readonly Subscriber _subscriber = Subscriber.ForUser("demouser@microsoft.com", "demouser@microsoft.com");

    private SubscriptionService NewService(KeyedAsyncLock? locks = null)
        => new(_billing, locks ?? new KeyedAsyncLock(), Substitute.For<IAppLogger<SubscriptionService>>());

    [Fact]
    public async Task CreatesCustomerAndSubscription()
    {
        var result = await NewService().SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.Equal("pro", result.Subscription.PlanHandle);
        Assert.Equal("eshoponweb:demouser@microsoft.com", Assert.Single(_billing.Customers).Reference);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task ReturnsExistingSubscriptionWhenRepeated()
    {
        var service = NewService();
        var first = await service.SubscribeAsync(_subscriber, "pro");

        var second = await service.SubscribeAsync(_subscriber, "PRO");

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task CreatesOnceForConcurrentRequests()
    {
        var locks = new KeyedAsyncLock();

        var results = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => NewService(locks).SubscribeAsync(_subscriber, "pro")));

        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
        Assert.Single(results, r => r.Created);
    }

    [Fact]
    public async Task CreatesOnceForConcurrentRequestsOnSeparateInstances()
    {
        // Separate locks, as on separate servers: only the unique references protect here.
        var results = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => NewService().SubscribeAsync(_subscriber, "pro")));

        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    [InlineData("failed_to_create")]
    [InlineData("trial_ended")]
    public async Task SubscribesAgainAfterSubscriptionEnded(string endedState)
    {
        var service = NewService();
        var first = await service.SubscribeAsync(_subscriber, "pro");
        _billing.SetState(first.Subscription.Id, endedState);

        var second = await service.SubscribeAsync(_subscriber, "pro");

        Assert.True(second.Created);
        Assert.NotEqual(first.Subscription.Reference, second.Subscription.Reference);
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("suspended")]
    [InlineData("awaiting_signup")]
    [InlineData("some_future_state")]
    public async Task DoesNotEnrollTwiceWhileSubscriptionCanStillBill(string state)
    {
        var service = NewService();
        var first = await service.SubscribeAsync(_subscriber, "pro");
        _billing.SetState(first.Subscription.Id, state);

        var second = await service.SubscribeAsync(_subscriber, "pro");

        Assert.False(second.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task AllowsASecondPlan()
    {
        var service = NewService();
        await service.SubscribeAsync(_subscriber, "pro");

        var result = await service.SubscribeAsync(_subscriber, "basic");

        Assert.True(result.Created);
        Assert.Equal(2, _billing.Subscriptions.Count);
        Assert.Single(_billing.Customers);
    }

    [Fact]
    public async Task RejectsPlanOutsideTheCatalogWithoutCreatingAnything()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(
            () => NewService().SubscribeAsync(_subscriber, "not-a-plan"));

        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task RefusesAPlanThatRequiresAPaymentMethod()
    {
        await Assert.ThrowsAsync<BillingRejectedException>(
            () => NewService().SubscribeAsync(_subscriber, "card-only"));

        Assert.Empty(_billing.Subscriptions);
    }

    [Fact]
    public async Task ReturnsSubscriptionWhenTheCreateResponseIsLost()
    {
        _billing.FailAfterCreate = new BillingUnavailableException("timed out");

        var result = await NewService().SubscribeAsync(_subscriber, "pro");

        Assert.Equal("pro", result.Subscription.PlanHandle);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task ReportsTheRejectionWhenNothingWasCreated()
    {
        _billing.FailCreate = new BillingRejectedException(new[] { "No payment method was on file" });

        var exception = await Assert.ThrowsAsync<BillingRejectedException>(
            () => NewService().SubscribeAsync(_subscriber, "pro"));

        Assert.Equal("No payment method was on file", exception.Message);
    }

    [Fact]
    public async Task ListingDoesNotCreateACustomer()
    {
        var subscriptions = await NewService().ListSubscriptionsAsync(_subscriber);

        Assert.Empty(subscriptions);
        Assert.Empty(_billing.Customers);
    }
}
