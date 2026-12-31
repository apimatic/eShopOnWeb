using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private const string User = "Shopper@Example.com";

    private readonly FakeBillingGateway _billing = new();
    private readonly ISubscriberProfileProvider _profiles = Substitute.For<ISubscriberProfileProvider>();
    private readonly TimeProvider _clock = Substitute.For<TimeProvider>();

    public Subscribe()
    {
        _profiles.FindAsync(User, Arg.Any<CancellationToken>())
            .Returns(new SubscriberProfile(User, User, "Shopper", "Test"));
        _clock.GetUtcNow().Returns(new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero));
    }

    // Each service gets its own coordinator unless one is shared, like separate application instances.
    private SubscriptionService CreateService(SubscriptionRequestCoordinator? coordinator = null) =>
        new(_billing, _profiles, coordinator ?? new SubscriptionRequestCoordinator(), _clock)
        {
            DuplicateReadBackDelay = TimeSpan.FromMilliseconds(5)
        };

    [Fact]
    public async Task CreatesOneCustomerAndOneSubscription()
    {
        var result = await CreateService().SubscribeAsync(User, "pro");

        Assert.False(result.AlreadySubscribed);
        Assert.Equal("shopper@example.com", Assert.Single(_billing.Customers).Reference);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task ReturnsExistingSubscriptionWhenRepeated()
    {
        var service = CreateService();
        var first = await service.SubscribeAsync(User, "pro");

        var second = await service.SubscribeAsync(User, "PRO");

        Assert.True(second.AlreadySubscribed);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task CreatesNoDuplicatesForConcurrentRequests()
    {
        var coordinator = new SubscriptionRequestCoordinator();

        var results = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => CreateService(coordinator).SubscribeAsync(User, "pro")));

        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
        Assert.Single(results, r => !r.AlreadySubscribed);
    }

    [Fact]
    public async Task CreatesNoDuplicatesForConcurrentRequestsAcrossInstances()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => CreateService().SubscribeAsync(User, "pro")));

        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
    }

    [Fact]
    public async Task AllowsADifferentPlan()
    {
        var service = CreateService();
        await service.SubscribeAsync(User, "pro");

        var result = await service.SubscribeAsync(User, "basic");

        Assert.False(result.AlreadySubscribed);
        Assert.Equal(2, _billing.Subscriptions.Count);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    public async Task AllowsSigningUpAgainAfterSubscriptionEnds(string endedState)
    {
        var service = CreateService();
        await service.SubscribeAsync(User, "pro");
        var (customerId, subscription) = _billing.Subscriptions[0];
        _billing.Subscriptions[0] = (customerId, subscription with { State = endedState });

        var result = await service.SubscribeAsync(User, "pro");

        Assert.False(result.AlreadySubscribed);
        Assert.Equal(2, _billing.Subscriptions.Count);
    }

    [Fact]
    public async Task TreatsOnHoldSubscriptionAsOngoing()
    {
        var service = CreateService();
        await service.SubscribeAsync(User, "pro");
        var (customerId, subscription) = _billing.Subscriptions[0];
        _billing.Subscriptions[0] = (customerId, subscription with { State = "on_hold" });

        Assert.True((await service.SubscribeAsync(User, "pro")).AlreadySubscribed);
    }

    [Fact]
    public async Task ReadsBackTheSubscriptionWhenTheCreateTimesOutAfterSucceeding()
    {
        _billing.OnCreateSubscription = (customerId, plan) =>
        {
            _billing.Add(customerId, plan);
            throw new BillingUnavailableException("timeout") { OutcomeUnknown = true, IsTimeout = true };
        };

        var result = await CreateService().SubscribeAsync(User, "pro");

        Assert.Equal(1, result.Subscription.Id);
    }

    [Fact]
    public async Task ReportsInProgressWhenADuplicateCannotBeReadBack()
    {
        _billing.OnCreateSubscription = (_, _) => throw new BillingDuplicateRequestException();

        await Assert.ThrowsAsync<SubscriptionInProgressException>(() => CreateService().SubscribeAsync(User, "pro"));
    }

    [Fact]
    public async Task CanRetryImmediatelyAfterARejection()
    {
        var service = CreateService();
        _billing.OnCreateSubscription = (_, _) => throw new BillingRejectedException(new[] { "No" });
        await Assert.ThrowsAsync<BillingRejectedException>(() => service.SubscribeAsync(User, "pro"));
        _billing.OnCreateSubscription = null;

        var result = await service.SubscribeAsync(User, "pro");

        Assert.False(result.AlreadySubscribed);
    }

    [Fact]
    public async Task RejectsPlansOutsideTheCatalog()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => CreateService().SubscribeAsync(User, "other"));

        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task RejectsPlansThatNeedAPaymentMethod()
    {
        await Assert.ThrowsAsync<BillingRejectedException>(() => CreateService().SubscribeAsync(User, "carded"));

        Assert.Empty(_billing.Subscriptions);
    }

    [Fact]
    public async Task ListsNothingAndCreatesNothingForAUserWithoutABillingCustomer()
    {
        Assert.Empty(await CreateService().ListSubscriptionsAsync(User));
        Assert.Empty(_billing.Customers);
    }
}
