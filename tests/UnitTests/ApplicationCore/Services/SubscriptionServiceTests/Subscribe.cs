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
    private readonly Subscriber _shopper = new("Shopper@Example.com", "shopper@example.com");

    private SubscriptionService Service() =>
        new(_billing, Substitute.For<IAppLogger<SubscriptionService>>());

    [Fact]
    public async Task CreatesTheCustomerAndSubscription()
    {
        var result = await Service().SubscribeAsync(_shopper, "pro");

        Assert.True(result.Created);
        Assert.Equal("eshopweb:shopper@example.com:pro:1", result.Subscription.Reference);
        Assert.Equal("eshopweb:shopper@example.com", Assert.Single(_billing.Customers).Key);
    }

    [Fact]
    public async Task ReturnsTheExistingSubscriptionWhenRepeated()
    {
        var first = await Service().SubscribeAsync(_shopper, "pro");
        var second = await Service().SubscribeAsync(_shopper, "PRO");

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_billing.Subscriptions);
        Assert.Single(_billing.Customers);
    }

    [Fact]
    public async Task CreatesOneSubscriptionForConcurrentRequests()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(_ => Service().SubscribeAsync(_shopper, "pro")));

        Assert.Single(results, r => r.Created);
        Assert.Single(_billing.Subscriptions);
        Assert.Single(_billing.Customers);
    }

    [Fact]
    public async Task AllowsADifferentPlanAlongsideTheFirst()
    {
        await Service().SubscribeAsync(_shopper, "pro");
        var other = await Service().SubscribeAsync(_shopper, "basic");

        Assert.True(other.Created);
        Assert.Equal(2, _billing.Subscriptions.Count);
    }

    [Fact]
    public async Task TakesANewReferenceAfterCancellation()
    {
        await Service().SubscribeAsync(_shopper, "pro");
        _billing.Subscriptions[0] = _billing.Subscriptions[0] with { State = "canceled" };

        var again = await Service().SubscribeAsync(_shopper, "pro");

        Assert.True(again.Created);
        Assert.EndsWith(":pro:2", again.Subscription.Reference);
    }

    [Theory]
    [InlineData("active")]
    [InlineData("pending")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("a_state_added_later")]
    public async Task DoesNotDuplicateASubscriptionThatHasNotEnded(string state)
    {
        await Service().SubscribeAsync(_shopper, "pro");
        _billing.Subscriptions[0] = _billing.Subscriptions[0] with { State = state };

        var again = await Service().SubscribeAsync(_shopper, "pro");

        Assert.False(again.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task ReturnsTheWinnerWhenAnotherInstanceTookTheReference()
    {
        _billing.OnNextCreate = request =>
        {
            _billing.Add(request);
            throw new BillingRejectedException(new[] { "Reference: must be unique - that value has been taken." });
        };

        var result = await Service().SubscribeAsync(_shopper, "pro");

        Assert.False(result.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task RecoversWhenTheResponseToACreateIsLost()
    {
        _billing.OnNextCreate = request =>
        {
            _billing.Add(request);
            throw new BillingUnavailableException("timeout", outcomeUnknown: true);
        };

        var result = await Service().SubscribeAsync(_shopper, "pro");

        Assert.True(result.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task ReportsTheFailureWhenNothingWasCreated()
    {
        _billing.OnNextCreate = _ => throw new BillingUnavailableException("timeout", outcomeUnknown: true);

        await Assert.ThrowsAsync<BillingUnavailableException>(() => Service().SubscribeAsync(_shopper, "pro"));
        Assert.Empty(_billing.Subscriptions);
    }

    [Fact]
    public async Task ReportsAConflictWhenTheReferenceBelongsToSomeoneElse()
    {
        _billing.OnNextCreate = request =>
        {
            _billing.Add(request with { CustomerId = 999 });
            throw new BillingRejectedException(new[] { "Reference: must be unique - that value has been taken." });
        };

        await Assert.ThrowsAsync<SubscriptionConflictException>(() => Service().SubscribeAsync(_shopper, "pro"));
    }

    [Theory]
    [InlineData("no-such-plan", typeof(SubscriptionPlanNotFoundException))]
    [InlineData("card-only", typeof(PaymentMethodRequiredException))]
    public async Task RefusesAPlanTheStoreCannotSell(string planHandle, Type expected)
    {
        await Assert.ThrowsAsync(expected, () => Service().SubscribeAsync(_shopper, planHandle));
        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task ListingDoesNotCreateACustomer()
    {
        Assert.Empty(await Service().ListSubscriptionsAsync(_shopper));
        Assert.Empty(_billing.Customers);
    }
}
