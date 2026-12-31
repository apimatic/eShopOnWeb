using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private readonly FakeBillingGateway _billing = new();

    // Unique per test: the service's locks are shared by the whole process.
    private readonly Shopper _shopper;

    public Subscribe()
    {
        var email = $"{Guid.NewGuid():N}@example.com";
        _shopper = new Shopper(email, email);
    }

    private SubscriptionService Service() => new(_billing);

    private string Reference => SubscriptionService.CustomerReferenceFor(_shopper.UserName);

    [Fact]
    public async Task CreatesCustomerAndSubscriptionTheFirstTime()
    {
        var result = await Service().SubscribeAsync(_shopper, "pro");

        Assert.True(result.Created);
        Assert.Equal($"{Reference}:pro:1", result.Subscription.Reference);
        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task ReturnsTheExistingSubscriptionWhenRepeated()
    {
        var first = await Service().SubscribeAsync(_shopper, "pro");
        var second = await Service().SubscribeAsync(_shopper, "PRO");

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task CreatesOnlyOnceForConcurrentRequests()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Service().SubscribeAsync(_shopper, "pro")));

        Assert.Single(results, r => r.Created);
        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task TreatsUserNamesCaseInsensitively()
    {
        await Service().SubscribeAsync(_shopper, "pro");
        var result = await Service().SubscribeAsync(_shopper with { UserName = _shopper.UserName.ToUpperInvariant() }, "pro");

        Assert.False(result.Created);
        Assert.Single(_billing.Customers);
    }

    [Fact]
    public async Task ReturnsTheWinnersSubscriptionWhenAnotherProcessGetsThereFirst()
    {
        _billing.OnNextCreateSubscription = (customerId, plan, reference) => _billing.Add(customerId, plan, reference);

        var result = await Service().SubscribeAsync(_shopper, "pro");

        Assert.False(result.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task ReportsSuccessWhenOnlyTheReplyWasLost()
    {
        _billing.OnNextCreateSubscription = (customerId, plan, reference) =>
        {
            _billing.Add(customerId, plan, reference);
            throw new BillingUnavailableException("timed out");
        };

        var result = await Service().SubscribeAsync(_shopper, "pro");

        Assert.True(result.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task SurfacesTheFailureWhenNothingWasCreated()
    {
        _billing.OnNextCreateSubscription = (_, _, _) => throw new BillingUnavailableException("timed out");

        await Assert.ThrowsAsync<BillingUnavailableException>(() => Service().SubscribeAsync(_shopper, "pro"));
        Assert.Empty(_billing.Subscriptions);
    }

    [Fact]
    public async Task AllowsSubscribingAgainAfterCancellation()
    {
        var first = await Service().SubscribeAsync(_shopper, "pro");
        _billing.Cancel(first.Subscription.Id);

        var second = await Service().SubscribeAsync(_shopper, "pro");

        Assert.True(second.Created);
        Assert.Equal($"{Reference}:pro:2", second.Subscription.Reference);
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("trialing")]
    public async Task DoesNotDoubleUpOnASubscriptionThatHasNotEnded(string state)
    {
        await Service().SubscribeAsync(_shopper, "basic");
        _billing.Add(_billing.Customers[Reference], "pro", "created-elsewhere", state);

        var result = await Service().SubscribeAsync(_shopper, "pro");

        Assert.False(result.Created);
    }

    [Fact]
    public async Task RejectsAPlanOutsideTheProductFamily()
    {
        await Assert.ThrowsAsync<PlanNotFoundException>(() => Service().SubscribeAsync(_shopper, "other"));
        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task RejectsAPlanThatNeedsAPaymentMethod()
    {
        await Assert.ThrowsAsync<BillingRejectedException>(() => Service().SubscribeAsync(_shopper, "card-only"));
        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task ListingDoesNotCreateACustomer()
    {
        var subscriptions = await Service().GetSubscriptionsAsync(_shopper);

        Assert.Empty(subscriptions);
        Assert.Empty(_billing.Customers);
    }
}
