using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private readonly FakeBillingGateway _billing = new();
    private readonly SubscriberLock _lock = new();
    private readonly Subscriber _subscriber = new("Shopper@Example.com", "Shopper@Example.com");

    private SubscriptionService Service(SubscriberLock? subscriberLock = null) =>
        new(_billing, subscriberLock ?? _lock, Substitute.For<IAppLogger<SubscriptionService>>());

    [Fact]
    public async Task CreatesCustomerAndSubscriptionTheFirstTime()
    {
        var result = await Service().SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.Equal("active", result.Subscription.State);
        Assert.Equal(29900, result.Subscription.PriceInCents);
        Assert.NotNull(result.Subscription.NextBillingDate);
        var customer = Assert.Single(_billing.Customers);
        Assert.Equal("shopper@example.com", customer.Reference);
        Assert.Equal($"eshop:{customer.Id}:pro:1", result.Subscription.Reference);
    }

    [Fact]
    public async Task ReturnsTheExistingSubscriptionWhenRepeated()
    {
        var first = await Service().SubscribeAsync(_subscriber, "pro");
        var second = await Service().SubscribeAsync(new Subscriber("shopper@example.com", null), "PRO");

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task CreatesOneSubscriptionForConcurrentRequests()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => Task.Run(() => Service().SubscribeAsync(_subscriber, "pro"))));

        Assert.Single(results, r => r.Created);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task CreatesOneSubscriptionAcrossInstancesThatDoNotShareALock()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => Task.Run(() => Service(new SubscriberLock()).SubscribeAsync(_subscriber, "pro"))));

        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task AllowsOneSubscriptionPerPlan()
    {
        await Service().SubscribeAsync(_subscriber, "pro");
        var basic = await Service().SubscribeAsync(_subscriber, "basic");

        Assert.True(basic.Created);
        Assert.Equal(2, _billing.Subscriptions.Count);
        Assert.Single(_billing.Customers);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    [InlineData("trial_ended")]
    [InlineData("failed_to_create")]
    public async Task SubscribesAgainAfterTheSubscriptionEnded(string endedState)
    {
        var customer = _billing.AddCustomer("shopper@example.com");
        _billing.AddSubscription(customer.Id, FakeBillingGateway.Pro, $"eshop:{customer.Id}:pro:1", endedState);

        var result = await Service().SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.Equal($"eshop:{customer.Id}:pro:2", result.Subscription.Reference);
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("trialing")]
    [InlineData("some_future_state")]
    public async Task DoesNotDuplicateASubscriptionThatHasNotEnded(string state)
    {
        var customer = _billing.AddCustomer("shopper@example.com");
        _billing.AddSubscription(customer.Id, FakeBillingGateway.Pro, null, state);

        var result = await Service().SubscribeAsync(_subscriber, "pro");

        Assert.False(result.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task ThrowsForAnUnknownPlanWithoutCreatingACustomer()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => Service().SubscribeAsync(_subscriber, "nope"));

        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task UsesTheCustomerCreatedByAConcurrentWriter()
    {
        _billing.BeforeCreateCustomer = () =>
        {
            _billing.BeforeCreateCustomer = null;
            _billing.AddCustomer("shopper@example.com");
        };

        var result = await Service().SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.Single(_billing.Customers);
    }

    [Fact]
    public async Task FindsTheSubscriptionWhenTheResponseToASuccessfulCreateIsLost()
    {
        _billing.BeforeCreateSubscription = () =>
        {
            _billing.BeforeCreateSubscription = null;
            _billing.AddSubscription(_billing.Customers[0].Id, FakeBillingGateway.Pro, "written-before-timeout");
            throw new BillingUnavailableException("timed out");
        };

        var result = await Service().SubscribeAsync(_subscriber, "pro");

        Assert.False(result.Created);
        Assert.Equal("written-before-timeout", result.Subscription.Reference);
    }

    [Fact]
    public async Task SurfacesARejectionWhenNothingWasCreated()
    {
        _billing.BeforeCreateSubscription = () => throw new BillingRejectedException(new[] { "Payment profile: cannot be blank." });

        var exception = await Assert.ThrowsAsync<BillingRejectedException>(() => Service().SubscribeAsync(_subscriber, "pro"));

        Assert.Equal("Payment profile: cannot be blank.", exception.Message);
        Assert.Empty(_billing.Subscriptions);
    }

    [Fact]
    public async Task ListingDoesNotCreateACustomer()
    {
        var subscriptions = await Service().ListSubscriptionsAsync(_subscriber);

        Assert.Empty(subscriptions);
        Assert.Empty(_billing.Customers);
    }
}
