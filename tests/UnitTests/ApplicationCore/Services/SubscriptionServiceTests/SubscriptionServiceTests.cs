using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class SubscriptionServiceTests
{
    private readonly FakeBillingGateway _billing = new();
    private readonly SubscriberLock _lock = new();
    private readonly Subscriber _shopper = Subscriber.FromUser("Shopper@Example.com", "Shopper@Example.com");

    private SubscriptionService CreateService(SubscriberLock? subscriberLock = null) =>
        new(_billing, subscriberLock ?? _lock, Substitute.For<IAppLogger<SubscriptionService>>());

    [Fact]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => CreateService().SubscribeAsync(_shopper, "pro")));

        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
        Assert.Single(results, r => !r.AlreadySubscribed);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
    }

    [Fact]
    public async Task SeparateInstancesStillCreateOnlyOneSubscription()
    {
        // Each instance has its own lock, so only the unique references protect against duplicates.
        var results = await Task.WhenAll(Enumerable.Range(0, 3)
            .Select(_ => CreateService(new SubscriberLock()).SubscribeAsync(_shopper, "pro")));

        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
    }

    [Fact]
    public async Task DifferentPlansAreSeparateSubscriptions()
    {
        await CreateService().SubscribeAsync(_shopper, "pro");
        var basic = await CreateService().SubscribeAsync(_shopper, "BASIC");

        Assert.False(basic.AlreadySubscribed);
        Assert.Equal(2, _billing.Subscriptions.Count);
        Assert.Single(_billing.Customers);
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    public async Task UnpaidOrPausedSubscriptionIsNotDuplicated(string state)
    {
        _billing.Customers.Add((1, _shopper.Reference));
        _billing.Add(1, "pro", "made-elsewhere", state);

        var result = await CreateService().SubscribeAsync(_shopper, "pro");

        Assert.True(result.AlreadySubscribed);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task CanResubscribeAfterCancellation()
    {
        _billing.Customers.Add((1, _shopper.Reference));
        _billing.Add(1, "pro", "shopper@example.com:pro:1", "canceled");

        var result = await CreateService().SubscribeAsync(_shopper, "pro");

        Assert.False(result.AlreadySubscribed);
        Assert.Equal("shopper@example.com:pro:2", result.Subscription.Reference);
    }

    [Fact]
    public async Task LostResponseIsRecoveredByLookup()
    {
        _billing.FailAfterCreateSubscription = new BillingUnavailableException("timeout", outcomeUnknown: true);

        var result = await CreateService().SubscribeAsync(_shopper, "pro");

        Assert.False(result.AlreadySubscribed);
        Assert.Equal(Assert.Single(_billing.Subscriptions).Id, result.Subscription.Id);
    }

    [Fact]
    public async Task FailureThatCreatedNothingIsReported()
    {
        _billing.BeforeCreateSubscription = (_, _, _) => throw new BillingUnavailableException("down", outcomeUnknown: true);

        await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateService().SubscribeAsync(_shopper, "pro"));
        Assert.Empty(_billing.Subscriptions);
    }

    [Fact]
    public async Task UnknownPlanCreatesNothing()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => CreateService().SubscribeAsync(_shopper, "nope"));
        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task PlanRequiringPaymentMethodIsRejected()
    {
        await Assert.ThrowsAsync<BillingRejectedException>(() => CreateService().SubscribeAsync(_shopper, "card-only"));
        Assert.Empty(_billing.Subscriptions);
    }

    [Fact]
    public async Task ListingDoesNotCreateACustomer()
    {
        Assert.Empty(await CreateService().ListSubscriptionsAsync(_shopper));
        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task ListingShowsOnlyThisShopsCatalog()
    {
        _billing.Customers.Add((1, _shopper.Reference));
        _billing.Add(1, "pro", "a");
        _billing.Add(1, "other", "b", family: "another-family");

        var subscriptions = await CreateService().ListSubscriptionsAsync(_shopper);

        Assert.Equal("a", Assert.Single(subscriptions).Reference);
    }

    [Fact]
    public void SubscriberReferenceIgnoresCase()
    {
        Assert.Equal("shopper@example.com", _shopper.Reference);
        Assert.Equal("Shopper", _shopper.FirstName);
    }
}
