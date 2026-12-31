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
    private readonly Subscriber _user = Subscriber.ForUser("Jane.Doe@example.com", "Jane.Doe@example.com");

    private SubscriptionService CreateService(KeyedAsyncLock? locks = null) => new(
        _billing,
        locks ?? new KeyedAsyncLock(),
        Substitute.For<IAppLogger<SubscriptionService>>(),
        new[] { TimeSpan.Zero });

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForNewUser()
    {
        var result = await CreateService().SubscribeAsync(_user, "pro");

        Assert.True(result.Created);
        Assert.Equal("jane.doe@example.com", Assert.Single(_billing.Customers).Reference);
        Assert.Equal("jane.doe@example.com:pro:1", Assert.Single(_billing.Subscriptions).Reference);
    }

    [Theory]
    [InlineData("active")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    public async Task ReturnsHeldSubscriptionInsteadOfCreatingAnother(string state)
    {
        _billing.Customers.Add(new BillingCustomer(7, _user.Reference));
        var held = _billing.Add(7, "pro", reference: null, state);

        var result = await CreateService().SubscribeAsync(_user, "pro");

        Assert.False(result.Created);
        Assert.Equal(held.Id, result.Subscription.Id);
        Assert.Equal(0, _billing.CreateSubscriptionCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription(bool sharedLock)
    {
        // Without a shared lock the callers behave like separate app instances.
        var locks = sharedLock ? new KeyedAsyncLock() : null;

        var results = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => Task.Run(() => CreateService(locks).SubscribeAsync(_user, "pro"))));

        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
        Assert.Single(results, r => r.Created);
        Assert.All(results, r => Assert.Equal(_billing.Subscriptions[0].Id, r.Subscription.Id));
    }

    [Fact]
    public async Task UsesNextReferenceAfterSubscriptionEnded()
    {
        _billing.Customers.Add(new BillingCustomer(7, _user.Reference));
        _billing.Add(7, "pro", $"{_user.Reference}:pro:1", "canceled");

        var result = await CreateService().SubscribeAsync(_user, "pro");

        Assert.True(result.Created);
        Assert.Equal($"{_user.Reference}:pro:2", result.Subscription.Reference);
    }

    [Fact]
    public async Task SkipsReferenceHeldByAnotherRecord()
    {
        _billing.Customers.Add(new BillingCustomer(7, _user.Reference));
        _billing.Add(99, "pro", $"{_user.Reference}:pro:1", "canceled");

        var result = await CreateService().SubscribeAsync(_user, "pro");

        Assert.True(result.Created);
        Assert.Equal($"{_user.Reference}:pro:2", result.Subscription.Reference);
    }

    [Fact]
    public async Task FindsSubscriptionWhenWriteSucceededButResponseWasLost()
    {
        _billing.OnCreateSubscription = reference =>
        {
            _billing.Add(1, "pro", reference);
            throw new BillingUnavailableException("timed out");
        };

        var result = await CreateService().SubscribeAsync(_user, "pro");

        Assert.False(result.Created);
        Assert.Single(_billing.Subscriptions);
        Assert.Equal(1, _billing.CreateSubscriptionCalls);
    }

    [Fact]
    public async Task DoesNotRetryAWriteWithUnknownOutcome()
    {
        _billing.OnCreateSubscription = _ => throw new BillingUnavailableException("timed out");

        await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateService().SubscribeAsync(_user, "pro"));

        Assert.Equal(1, _billing.CreateSubscriptionCalls);
    }

    [Fact]
    public async Task DoesNotRetryARefusal()
    {
        _billing.OnCreateSubscription = _ => throw new BillingRejectedException("No payment method");

        await Assert.ThrowsAsync<BillingRejectedException>(() => CreateService().SubscribeAsync(_user, "pro"));

        Assert.Equal(1, _billing.CreateSubscriptionCalls);
    }

    [Fact]
    public async Task WritesNothingForUnknownPlan()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(
            () => CreateService().SubscribeAsync(_user, "nope"));

        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task WritesNothingForPlanRequiringPaymentMethod()
    {
        _billing.Plans.Add(FakeBillingGateway.Plan("card-only", 1250, requiresPaymentMethod: true));

        await Assert.ThrowsAsync<BillingRejectedException>(
            () => CreateService().SubscribeAsync(_user, "card-only"));

        Assert.Empty(_billing.Customers);
    }
}
