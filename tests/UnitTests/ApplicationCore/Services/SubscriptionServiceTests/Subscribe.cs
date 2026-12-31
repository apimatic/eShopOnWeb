using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private static readonly Subscriber Shopper = new("shopper@example.com", "shopper@example.com", "shopper", "eShopOnWeb");

    private readonly FakeBillingGateway _billing = new();
    private readonly SubscriberLock _lock = new();

    private SubscriptionService CreateService() =>
        new(_billing, _lock, Substitute.For<IAppLogger<SubscriptionService>>());

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForNewShopper()
    {
        var result = await CreateService().SubscribeAsync(Shopper, "pro");

        Assert.True(result.Created);
        Assert.Equal("pro", result.Subscription.PlanHandle);
        Assert.Equal("eshop:1:pro:1", result.Subscription.Reference);
        Assert.Single(_billing.Customers);
    }

    [Fact]
    public async Task ReturnsExistingSubscriptionWhenRepeated()
    {
        var first = await CreateService().SubscribeAsync(Shopper, "pro");
        var second = await CreateService().SubscribeAsync(Shopper, "PRO");

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task CreatesOnlyOnceUnderConcurrentRequests()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => CreateService().SubscribeAsync(Shopper, "pro")));

        Assert.Single(results, r => r.Created);
        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task CreatesOnlyOnceAcrossInstancesThatDoNotShareALock()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ =>
            new SubscriptionService(_billing, new SubscriberLock(), Substitute.For<IAppLogger<SubscriptionService>>())
                .SubscribeAsync(Shopper, "pro")));

        Assert.Single(results, r => r.Created);
        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
    }

    [Theory]
    [InlineData("on_hold")]
    [InlineData("past_due")]
    [InlineData("trialing")]
    public async Task DoesNotDuplicateASubscriptionThatHasNotEnded(string state)
    {
        _billing.Customers.Add(new BillingCustomer(1, Shopper.Reference));
        _billing.Add(1, "pro", state);

        var result = await CreateService().SubscribeAsync(Shopper, "pro");

        Assert.False(result.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task SubscribesAgainAfterCancellationWithAFreshReference()
    {
        _billing.Customers.Add(new BillingCustomer(1, Shopper.Reference));
        _billing.Add(1, "pro", "canceled", "eshop:1:pro:1");

        var result = await CreateService().SubscribeAsync(Shopper, "pro");

        Assert.True(result.Created);
        Assert.Equal("eshop:1:pro:2", result.Subscription.Reference);
    }

    [Fact]
    public async Task ReturnsTheSubscriptionWhenTheWriteWasAppliedButReportedAsFailed()
    {
        _billing.Customers.Add(new BillingCustomer(1, Shopper.Reference));
        _billing.FailAfterWrite = true;

        var result = await CreateService().SubscribeAsync(Shopper, "pro");

        Assert.False(result.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task RecoversACustomerWhoseCreationWasReportedAsFailed()
    {
        _billing.FailAfterWrite = true;
        var service = CreateService();

        var result = await service.SubscribeAsync(Shopper, "pro");

        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
        Assert.Equal("pro", result.Subscription.PlanHandle);
    }

    [Fact]
    public async Task SurfacesARejectedSubscription()
    {
        _billing.Customers.Add(new BillingCustomer(1, Shopper.Reference));
        _billing.RejectWrites = new BillingRejectedException(new[] { "nope" });

        var error = await Assert.ThrowsAsync<BillingRejectedException>(
            () => CreateService().SubscribeAsync(Shopper, "pro"));

        Assert.Equal("nope", error.Message);
        Assert.Empty(_billing.Subscriptions);
    }

    [Fact]
    public async Task RejectsAnUnknownPlanWithoutCreatingACustomer()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(
            () => CreateService().SubscribeAsync(Shopper, "missing"));

        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task RejectsAPlanThatNeedsAPaymentMethod()
    {
        await Assert.ThrowsAsync<PaymentMethodRequiredException>(
            () => CreateService().SubscribeAsync(Shopper, "card"));

        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task ListingDoesNotCreateACustomer()
    {
        var subscriptions = await CreateService().ListSubscriptionsAsync(Shopper);

        Assert.Empty(subscriptions);
        Assert.Empty(_billing.Customers);
    }
}
