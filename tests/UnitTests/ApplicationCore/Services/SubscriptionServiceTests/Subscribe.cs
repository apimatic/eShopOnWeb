using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private const string USER = "shopper@example.com";
    private readonly FakeBillingGateway _gateway = new();
    private readonly IUserEmailProvider _emailProvider = Substitute.For<IUserEmailProvider>();
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _service = new SubscriptionService(_gateway, _emailProvider, Substitute.For<IAppLogger<SubscriptionService>>());
    }

    [Fact]
    public async Task CreatesCustomerAndSubscription()
    {
        _emailProvider.GetEmailAsync(USER).Returns("billing@example.com");

        var result = await _service.SubscribeAsync(USER, "pro");

        Assert.False(result.AlreadySubscribed);
        Assert.Equal("pro", result.Subscription.PlanHandle);
        var customer = Assert.Single(_gateway.Customers.Values).Details;
        Assert.Equal("billing@example.com", customer.Email);
        Assert.Equal("shopper", customer.FirstName);
    }

    [Fact]
    public async Task ReturnsExistingSubscriptionWhenRepeated()
    {
        var first = await _service.SubscribeAsync(USER, "pro");
        var second = await _service.SubscribeAsync("Shopper@Example.com", "pro");

        Assert.True(second.AlreadySubscribed);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_gateway.Customers);
        Assert.Single(_gateway.Subscriptions);
    }

    [Fact]
    public async Task CreatesOneCustomerAndSubscriptionWhenConcurrent()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 25).Select(_ => _service.SubscribeAsync(USER, "pro")));

        Assert.Single(_gateway.Customers);
        Assert.Single(_gateway.Subscriptions);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
        Assert.Single(results, r => !r.AlreadySubscribed);
    }

    [Fact]
    public async Task CreatesNewSubscriptionOncePreviousOneHasEnded()
    {
        for (var i = 1; i <= 3; i++)
        {
            var result = await _service.SubscribeAsync(USER, "pro");
            Assert.False(result.AlreadySubscribed);
            Assert.EndsWith($"-pro-{i}", result.Subscription.Reference);
            _gateway.End(result.Subscription);
        }
    }

    [Fact]
    public async Task KeepsUsersAndPlansApart()
    {
        await _service.SubscribeAsync(USER, "pro");
        await _service.SubscribeAsync(USER, "basic");
        await _service.SubscribeAsync("other@example.com", "pro");

        Assert.Equal(2, _gateway.Customers.Count);
        Assert.Equal(2, (await _service.ListSubscriptionsAsync(USER)).Count);
        Assert.Single(await _service.ListSubscriptionsAsync("other@example.com"));
    }

    [Fact]
    public async Task ThrowsGivenUnknownPlanWithoutCreatingCustomer()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _service.SubscribeAsync(USER, "nope"));
        Assert.Empty(_gateway.Customers);
    }

    [Fact]
    public async Task ThrowsGivenPlanRequiringPaymentMethodWithoutCreatingCustomer()
    {
        await Assert.ThrowsAsync<BillingRequestRejectedException>(() => _service.SubscribeAsync(USER, "card-only"));
        Assert.Empty(_gateway.Customers);
    }

    [Fact]
    public async Task SurfacesGenuineRejection()
    {
        await _service.SubscribeAsync(USER, "basic");
        _gateway.RejectCreatesWith = "Not today";

        var existingCustomer = await Assert.ThrowsAsync<BillingRequestRejectedException>(() => _service.SubscribeAsync(USER, "pro"));
        var newCustomer = await Assert.ThrowsAsync<BillingRequestRejectedException>(() => _service.SubscribeAsync("other@example.com", "pro"));

        Assert.Equal("Not today", existingCustomer.Message);
        Assert.Equal("Not today", newCustomer.Message);
    }

    [Fact]
    public async Task ListsLiveSubscriptionsFirstAndNothingForUnknownUser()
    {
        Assert.Empty(await _service.ListSubscriptionsAsync(USER));

        var live = await _service.SubscribeAsync(USER, "basic");
        var ended = await _service.SubscribeAsync(USER, "pro");
        _gateway.End(ended.Subscription);

        var subscriptions = await _service.ListSubscriptionsAsync(USER);
        Assert.Equal(new[] { live.Subscription.Id, ended.Subscription.Id }, subscriptions.Select(s => s.Id));
    }
}
