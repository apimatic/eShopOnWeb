using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private const string UserName = "shopper@example.com";

    private readonly FakeBillingGateway _gateway = new();
    private readonly ISubscriberDirectory _directory = Substitute.For<ISubscriberDirectory>();
    private readonly SubscriptionService _service;
    private readonly string _reference = new Subscriber(UserName, null).BillingReference;

    public Subscribe()
    {
        _directory.FindAsync(UserName).Returns(new Subscriber(UserName, UserName));
        _service = new SubscriptionService(_gateway, _directory, Substitute.For<IAppLogger<SubscriptionService>>());
    }

    [Fact]
    public async Task CreatesCustomerAndSubscription()
    {
        var result = await _service.SubscribeAsync(UserName, "pro");

        Assert.True(result.Created);
        Assert.Equal("pro", result.Subscription.PlanHandle);
        Assert.Equal(_reference, Assert.Single(_gateway.Customers).Key);
        Assert.Equal($"{_reference}:pro", Assert.Single(_gateway.Subscriptions).Key);
    }

    [Fact]
    public async Task ReturnsExistingSubscriptionWhenRepeated()
    {
        var first = await _service.SubscribeAsync(UserName, "pro");
        var second = await _service.SubscribeAsync(UserName, "PRO");

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_gateway.Subscriptions);
    }

    [Fact]
    public async Task CreatesOnlyOneSubscriptionForConcurrentRequests()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(() => _service.SubscribeAsync(UserName, "pro"))));

        Assert.Single(results, r => r.Created);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
        Assert.Single(_gateway.Customers);
        Assert.Single(_gateway.Subscriptions);
    }

    [Fact]
    public async Task UsesCustomerAndSubscriptionCreatedMeanwhileByAnotherInstance()
    {
        _gateway.BeforeCreateCustomer = () => Task.FromResult(_gateway.Customers.TryAdd(_reference, 1));
        _gateway.BeforeCreateSubscription = () =>
            Task.FromResult(_gateway.Subscriptions.TryAdd($"{_reference}:pro", FakeBillingGateway.Subscription(2, "pro", "active")));

        var result = await _service.SubscribeAsync(UserName, "pro");

        Assert.False(result.Created);
        Assert.Equal(2, result.Subscription.Id);
        Assert.Single(_gateway.Customers);
        Assert.Single(_gateway.Subscriptions);
    }

    [Fact]
    public async Task FindsSubscriptionWhenResponseWasLost()
    {
        _gateway.AfterCreateSubscription = new BillingUnavailableException();

        var result = await _service.SubscribeAsync(UserName, "pro");

        Assert.Equal(Assert.Single(_gateway.Subscriptions).Value.Id, result.Subscription.Id);
    }

    [Fact]
    public async Task ReportsRejectionByBillingSystem()
    {
        _gateway.BeforeCreateSubscription = () => throw new BillingRejectedException(new[] { "Nope." });

        var exception = await Assert.ThrowsAsync<BillingRejectedException>(() => _service.SubscribeAsync(UserName, "pro"));

        Assert.Equal("Nope.", exception.Message);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    [InlineData("trial_ended")]
    [InlineData("failed_to_create")]
    public async Task CreatesNewSubscriptionAfterPreviousOneEnded(string state)
    {
        _gateway.Customers[_reference] = 1;
        _gateway.Subscriptions[$"{_reference}:pro"] = FakeBillingGateway.Subscription(2, "pro", state);

        var result = await _service.SubscribeAsync(UserName, "pro");

        Assert.True(result.Created);
        Assert.Contains($"{_reference}:pro:after-2", _gateway.Subscriptions.Keys);
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("some_future_state")]
    public async Task TreatsAnyOtherStateAsSubscribed(string state)
    {
        _gateway.Customers[_reference] = 1;
        _gateway.Subscriptions["created-elsewhere"] = FakeBillingGateway.Subscription(2, "pro", state);

        var result = await _service.SubscribeAsync(UserName, "pro");

        Assert.False(result.Created);
        Assert.Equal(2, result.Subscription.Id);
    }

    [Fact]
    public async Task AllowsSubscribingToAnotherPlan()
    {
        await _service.SubscribeAsync(UserName, "basic");
        var result = await _service.SubscribeAsync(UserName, "pro");

        Assert.True(result.Created);
        Assert.Single(_gateway.Customers);
        Assert.Equal(2, _gateway.Subscriptions.Count);
    }

    [Fact]
    public async Task CreatesNothingWhenPlanIsUnknownOrNeedsPaymentMethod()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _service.SubscribeAsync(UserName, "nope"));
        await Assert.ThrowsAsync<PaymentMethodRequiredException>(() => _service.SubscribeAsync(UserName, "card-only"));

        Assert.Empty(_gateway.Customers);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("deleted@example.com")]
    public async Task RejectsUnknownUser(string? userName)
    {
        await Assert.ThrowsAsync<SubscriberNotFoundException>(() => _service.SubscribeAsync(userName, "pro"));
    }

    [Fact]
    public async Task ListsNothingForUserWithoutCustomer()
    {
        Assert.Empty(await _service.ListSubscriptionsAsync(UserName));
        Assert.Empty(_gateway.Customers);
    }

    [Fact]
    public void BillingReferenceIgnoresCasing()
    {
        Assert.Equal(_reference, new Subscriber("Shopper@Example.COM", null).BillingReference);
        Assert.NotEqual(_reference, new Subscriber("other@example.com", null).BillingReference);
    }
}
