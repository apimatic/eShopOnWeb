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
    private readonly Subscriber _subscriber = new("Shopper@Example.com", "shopper@example.com");
    private const string FirstProReference = "eshoponweb:shopper@example.com:pro:1";

    private SubscriptionService CreateService(KeyedLock? keyedLock = null) =>
        new(_billing, keyedLock ?? new KeyedLock(), Substitute.For<IAppLogger<SubscriptionService>>());

    [Fact]
    public async Task CreatesCustomerAndSubscription()
    {
        var result = await CreateService().SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.Equal(FirstProReference, result.Subscription.Reference);
        Assert.Equal(1, _billing.CustomerCount);
    }

    [Fact]
    public async Task ReturnsExistingSubscriptionWhenRepeated()
    {
        var service = CreateService();
        var first = await service.SubscribeAsync(_subscriber, "pro");

        var second = await service.SubscribeAsync(_subscriber, "pro");

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_billing.Subscriptions);
    }

    [Theory]
    [InlineData(true)] // one instance, shared lock
    [InlineData(false)] // several instances, only the billing system's uniqueness to rely on
    public async Task CreatesOneSubscriptionForConcurrentRequests(bool sharedLock)
    {
        var keyedLock = new KeyedLock();

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            CreateService(sharedLock ? keyedLock : null).SubscribeAsync(_subscriber, "pro")));

        Assert.Single(_billing.Subscriptions);
        Assert.Equal(1, _billing.CustomerCount);
        Assert.Single(results, r => r.Created);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
    }

    [Fact]
    public async Task ReturnsTheWinnerWhenTheReferenceWasTakenMeanwhile()
    {
        var first = await CreateService().SubscribeAsync(_subscriber, "pro");
        _billing.ListIsStale = true;

        var second = await CreateService().SubscribeAsync(_subscriber, "pro");

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    public async Task AllowsSigningUpAgainAfterTheSubscriptionEnded(string state)
    {
        var service = CreateService();
        await service.SubscribeAsync(_subscriber, "pro");
        _billing.SetState(FirstProReference, state);

        var result = await service.SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.EndsWith(":pro:2", result.Subscription.Reference);
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    public async Task DoesNotDuplicateASubscriptionThatCanResume(string state)
    {
        var service = CreateService();
        await service.SubscribeAsync(_subscriber, "pro");
        _billing.SetState(FirstProReference, state);

        var result = await service.SubscribeAsync(_subscriber, "pro");

        Assert.False(result.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task RecoversWhenTheResponseToTheWriteIsLost()
    {
        _billing.LoseCreateResponse = true;

        var result = await CreateService().SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task ReportsFailureWhenTheWriteDidNotHappen()
    {
        _billing.FailCreate = true;

        var ex = await Assert.ThrowsAsync<BillingException>(() => CreateService().SubscribeAsync(_subscriber, "pro"));

        Assert.Equal(BillingError.Unavailable, ex.Error);
    }

    [Theory]
    [InlineData(null, BillingError.InvalidRequest)]
    [InlineData(" ", BillingError.InvalidRequest)]
    [InlineData("missing", BillingError.PlanNotFound)]
    [InlineData("card-only", BillingError.PaymentMethodRequired)]
    public async Task RefusesPlansThatCannotBeSubscribedWithoutCreatingAnything(string? planHandle, BillingError expected)
    {
        var ex = await Assert.ThrowsAsync<BillingException>(() => CreateService().SubscribeAsync(_subscriber, planHandle));

        Assert.Equal(expected, ex.Error);
        Assert.Equal(0, _billing.CustomerCount);
    }

    [Fact]
    public async Task ListsNothingForAShopperWhoIsNotABillingCustomerYet()
    {
        Assert.Empty(await CreateService().ListSubscriptionsAsync(_subscriber));
        Assert.Equal(0, _billing.CustomerCount);
    }
}
