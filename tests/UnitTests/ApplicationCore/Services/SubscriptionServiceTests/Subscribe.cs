using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private readonly FakeBillingGateway _billing = new();
    private readonly Subscriber _subscriber = Subscriber.Create("jane.doe@example.com");

    private SubscriptionService Service => new(_billing);

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForANewSubscriber()
    {
        var result = await Service.SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.Equal("pro", result.Subscription.PlanHandle);
        Assert.Equal("eshop-1-pro-1", result.Subscription.Reference);
        Assert.Single(_billing.Customers);
    }

    [Fact]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => Service.SubscribeAsync(_subscriber, "pro")));

        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
        Assert.Single(results, r => r.Created);
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("awaiting_signup")]
    public async Task ReturnsTheExistingSubscriptionWhileItHasNotEnded(string state)
    {
        var first = await Service.SubscribeAsync(_subscriber, "pro");
        _billing.SetState(first.Subscription.Id, state);

        var second = await Service.SubscribeAsync(_subscriber, "pro");

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
    }

    [Fact]
    public async Task CanSubscribeAgainAfterCancellation()
    {
        var first = await Service.SubscribeAsync(_subscriber, "pro");
        _billing.SetState(first.Subscription.Id, "canceled");

        var second = await Service.SubscribeAsync(_subscriber, "pro");

        Assert.True(second.Created);
        Assert.Equal("eshop-1-pro-2", second.Subscription.Reference);
    }

    [Fact]
    public async Task EachPlanIsSubscribedSeparately()
    {
        await Service.SubscribeAsync(_subscriber, "pro");
        var basic = await Service.SubscribeAsync(_subscriber, "basic");

        Assert.True(basic.Created);
        Assert.Single(_billing.Customers);
        Assert.Equal(2, _billing.Subscriptions.Count);
    }

    [Fact]
    public async Task ReturnsTheWinnerWhenAnotherProcessSubscribesFirst()
    {
        _billing.BeforeCreateSubscription = (customerId, plan, reference) => _billing.Add(customerId, plan, reference);

        var result = await Service.SubscribeAsync(_subscriber, "pro");

        Assert.False(result.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task RecoversWhenTheSubscriptionResponseIsLost()
    {
        _billing.Customers[_subscriber.Reference] = 1;
        _billing.FailNextWriteAfterApplying = new BillingException(BillingError.Unavailable, "timeout");

        var result = await Service.SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task RecoversWhenTheCustomerResponseIsLost()
    {
        _billing.FailNextWriteAfterApplying = new BillingException(BillingError.Unavailable, "timeout");

        var result = await Service.SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.Single(_billing.Customers);
    }

    [Fact]
    public async Task RejectsAPlanOutsideTheCatalogWithoutCreatingACustomer()
    {
        var exception = await Assert.ThrowsAsync<BillingException>(() => Service.SubscribeAsync(_subscriber, "nope"));

        Assert.Equal(BillingError.PlanNotFound, exception.Error);
        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task RejectsAPlanThatRequiresAPaymentMethod()
    {
        var exception = await Assert.ThrowsAsync<BillingException>(() => Service.SubscribeAsync(_subscriber, "card-only"));

        Assert.Equal(BillingError.PaymentMethodRequired, exception.Error);
        Assert.Empty(_billing.Subscriptions);
    }

    [Fact]
    public async Task ListingDoesNotCreateACustomer()
    {
        var subscriptions = await Service.ListSubscriptionsAsync(_subscriber);

        Assert.Empty(subscriptions);
        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public void SubscriberReferenceIgnoresUserNameCasing()
    {
        Assert.Equal(_subscriber.Reference, Subscriber.Create("Jane.Doe@Example.com").Reference);
        Assert.Equal("Jane", _subscriber.FirstName);
        Assert.Equal("Doe", _subscriber.LastName);
    }
}
