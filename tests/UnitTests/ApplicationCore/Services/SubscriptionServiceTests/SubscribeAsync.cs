using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class SubscribeAsync
{
    private static readonly Shopper Shopper = new("Jane.Doe@Example.com", "jane.doe@example.com");
    private const string CustomerReference = "eshop:jane.doe@example.com";

    private readonly FakeBillingGateway _billing = new();
    private readonly KeyedLock _locks = new();

    private SubscriptionService CreateService() =>
        new(_billing, _locks, Substitute.For<IAppLogger<SubscriptionService>>());

    [Fact]
    public async Task CreatesCustomerAndSubscription()
    {
        var result = await CreateService().SubscribeAsync(Shopper, "eshop-pro");

        Assert.True(result.Created);
        var customer = Assert.Single(_billing.Customers).Customer;
        Assert.Equal(CustomerReference, customer.Reference);
        Assert.Equal(("Jane", "Doe"), (customer.FirstName, customer.LastName));
        Assert.Equal($"{CustomerReference}:eshop-pro:1", result.Subscription.Reference);
    }

    [Fact]
    public async Task RepeatingReturnsTheExistingSubscription()
    {
        var first = await CreateService().SubscribeAsync(Shopper, "eshop-pro");
        var second = await CreateService().SubscribeAsync(Shopper, "ESHOP-PRO");

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => Task.Run(() => CreateService().SubscribeAsync(Shopper, "eshop-pro"))));

        Assert.Single(results, r => r.Created);
        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task ConcurrentRequestsOnSeparateInstancesCreateOneSubscription()
    {
        // Each instance has its own lock, so only the billing system's unique references protect us.
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(() =>
            new SubscriptionService(_billing, new KeyedLock(), Substitute.For<IAppLogger<SubscriptionService>>())
                .SubscribeAsync(Shopper, "eshop-pro"))));

        Assert.Single(results, r => r.Created);
        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task HoldingOnePlanDoesNotBlockAnother()
    {
        await CreateService().SubscribeAsync(Shopper, "eshop-pro");
        var result = await CreateService().SubscribeAsync(Shopper, "basic-plan");

        Assert.True(result.Created);
        Assert.Equal(2, _billing.Subscriptions.Count);
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("some_future_state")]
    public async Task DoesNotEnrollAgainWhileTheSubscriptionHasNotEnded(string state)
    {
        var customer = await _billing.CreateCustomerAsync(
            new NewBillingCustomer(CustomerReference, "Jane", "Doe", Shopper.Email), default);
        _billing.Add(customer.Id, "eshop-pro", reference: null, state);

        var result = await CreateService().SubscribeAsync(Shopper, "eshop-pro");

        Assert.False(result.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task WaitsForASubscriptionThatIsStillBeingCreated()
    {
        var customer = await _billing.CreateCustomerAsync(
            new NewBillingCustomer(CustomerReference, "Jane", "Doe", Shopper.Email), default);
        _billing.Add(customer.Id, "eshop-pro", reference: null, state: "pending");
        var listings = 0;
        _billing.BeforeList = () =>
        {
            if (++listings == 2)
            {
                var (id, subscription) = _billing.Subscriptions[0];
                _billing.Subscriptions[0] = (id, subscription with { State = "active" });
            }
        };

        var result = await CreateService().SubscribeAsync(Shopper, "eshop-pro");

        Assert.False(result.Created);
        Assert.Equal("active", result.Subscription.State);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task SubscribingAgainAfterCancellationUsesTheNextReference()
    {
        var customer = await _billing.CreateCustomerAsync(
            new NewBillingCustomer(CustomerReference, "Jane", "Doe", Shopper.Email), default);
        _billing.Add(customer.Id, "eshop-pro", $"{CustomerReference}:eshop-pro:1", "canceled");
        _billing.Add(customer.Id, "eshop-pro", $"{CustomerReference}:eshop-pro:not-a-number", "expired");

        var result = await CreateService().SubscribeAsync(Shopper, "eshop-pro");

        Assert.True(result.Created);
        Assert.Equal($"{CustomerReference}:eshop-pro:2", result.Subscription.Reference);
    }

    [Fact]
    public async Task ReportsSuccessWhenTheResponseIsLostAfterCreation()
    {
        _billing.FailAfterCreate = new BillingUnavailableException("timed out");

        var result = await CreateService().SubscribeAsync(Shopper, "eshop-pro");

        Assert.True(result.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task SurfacesTheFailureWhenNothingWasCreated()
    {
        _billing.BeforeCreate = _ => throw new BillingUnavailableException("down");

        await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateService().SubscribeAsync(Shopper, "eshop-pro"));
        Assert.Empty(_billing.Subscriptions);
    }

    [Fact]
    public async Task RejectsAnUnknownPlanWithoutCreatingACustomer()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => CreateService().SubscribeAsync(Shopper, "nope"));
        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task RejectsAPlanThatNeedsAPaymentMethod()
    {
        await Assert.ThrowsAsync<PaymentMethodRequiredException>(() => CreateService().SubscribeAsync(Shopper, "card-plan"));
        Assert.Empty(_billing.Subscriptions);
    }

    [Fact]
    public async Task ListingDoesNotCreateACustomer()
    {
        var subscriptions = await CreateService().ListSubscriptionsAsync(Shopper);

        Assert.Empty(subscriptions);
        Assert.Empty(_billing.Customers);
    }
}
