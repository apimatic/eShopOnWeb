using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class SubscribeTests
{
    private readonly FakeBillingGateway _billing = new();
    private readonly Shopper _shopper = new("Jane.Doe@example.com", "jane.doe@example.com");

    private SubscriptionService NewService(KeyedLock? locks = null) => new(_billing, locks ?? new KeyedLock());

    [Fact]
    public async Task CreatesOneCustomerAndOneSubscription()
    {
        var result = await NewService().SubscribeAsync(_shopper, "premium");

        Assert.True(result.Created);
        Assert.Equal("premium", result.Subscription.PlanHandle);
        Assert.Equal("eshop:jane.doe@example.com", Assert.Single(_billing.Customers).Reference);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task ReturnsTheExistingSubscriptionWhenRepeated()
    {
        var first = await NewService().SubscribeAsync(_shopper, "premium");
        var second = await NewService().SubscribeAsync(_shopper, "PREMIUM");

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_billing.Subscriptions);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // separate locks, as with several application instances
    public async Task DoesNotDuplicateUnderConcurrentRequests(bool sharedLock)
    {
        var locks = new KeyedLock();

        var results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => NewService(sharedLock ? locks : null).SubscribeAsync(_shopper, "premium")));

        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
        Assert.Single(results, r => r.Created);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("suspended")]
    public async Task TreatsProblemStatesAsStillSubscribed(string state)
    {
        var first = await NewService().SubscribeAsync(_shopper, "premium");
        _billing.SetState(first.Subscription.Id, state);

        var second = await NewService().SubscribeAsync(_shopper, "premium");

        Assert.False(second.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task AllowsResubscribingAfterCancellation()
    {
        var first = await NewService().SubscribeAsync(_shopper, "premium");
        _billing.SetState(first.Subscription.Id, "canceled");

        var second = await NewService().SubscribeAsync(_shopper, "premium");

        Assert.True(second.Created);
        Assert.NotEqual(first.Subscription.Reference, second.Subscription.Reference);
    }

    [Fact]
    public async Task SkipsAReferenceHeldByAnEndedSubscriptionThatIsNotListed()
    {
        await NewService().SubscribeAsync(_shopper, "starter");
        var customerId = _billing.Customers.Single().Id;
        _billing.Add(customerId + 1000, "premium", $"eshop:{customerId}:premium:1", "canceled");

        var result = await NewService().SubscribeAsync(_shopper, "premium");

        Assert.True(result.Created);
        Assert.Equal($"eshop:{customerId}:premium:2", result.Subscription.Reference);
    }

    [Fact]
    public async Task RecoversWhenTheReplyToACreateIsLost()
    {
        _billing.LoseNextSubscriptionReply = true;

        var result = await NewService().SubscribeAsync(_shopper, "premium");

        Assert.True(result.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task RejectsAPlanOutsideTheCatalogWithoutWritingAnything()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(
            () => NewService().SubscribeAsync(_shopper, "unknown"));

        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task RefusesAPlanThatNeedsAPaymentMethod()
    {
        var ex = await Assert.ThrowsAsync<BillingException>(
            () => NewService().SubscribeAsync(_shopper, "card-only"));

        Assert.Equal(BillingFailure.Rejected, ex.Failure);
        Assert.Empty(_billing.Subscriptions);
    }

    [Fact]
    public async Task ListsNothingForAShopperWithNoBillingCustomer()
    {
        Assert.Empty(await NewService().ListSubscriptionsAsync(_shopper));
        Assert.Empty(_billing.Customers);
    }
}
