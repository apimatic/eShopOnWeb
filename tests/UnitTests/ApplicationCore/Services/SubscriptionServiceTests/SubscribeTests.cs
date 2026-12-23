using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class SubscribeTests
{
    private const string CustomerReference = "eshop:shopper@example.com";
    private readonly Subscriber _subscriber = new("Shopper@Example.com", "shopper@example.com");
    private readonly FakeBillingGateway _billing = new();
    private readonly SubscriptionService _service;

    public SubscribeTests()
    {
        _service = new SubscriptionService(_billing, Substitute.For<IAppLogger<SubscriptionService>>());
    }

    [Fact]
    public async Task CreatesCustomerAndSubscriptionWithReferencesDerivedFromTheUser()
    {
        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.Equal(CustomerReference, Assert.Single(_billing.Customers).Reference);
        Assert.Equal($"{CustomerReference}:pro", Assert.Single(_billing.Subscriptions).Reference);
    }

    [Fact]
    public async Task ReturnsTheExistingSubscriptionWhenRepeated()
    {
        var first = await _service.SubscribeAsync(_subscriber, "pro");
        var second = await _service.SubscribeAsync(_subscriber, "PRO");

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task CreatesOnlyOneSubscriptionForConcurrentRequests()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => _service.SubscribeAsync(_subscriber, "pro")));

        Assert.Single(results, r => r.Created);
        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task AllowsOneSubscriptionPerPlan()
    {
        await _service.SubscribeAsync(_subscriber, "pro");
        var basic = await _service.SubscribeAsync(_subscriber, "basic");

        Assert.True(basic.Created);
        Assert.Equal(2, _billing.Subscriptions.Count);
        Assert.Single(_billing.Customers);
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("trialing")]
    public async Task TreatsAnUnfinishedSubscriptionAsExisting(string state)
    {
        var first = await _service.SubscribeAsync(_subscriber, "pro");
        _billing.SetState(first.Subscription.Id, state);

        var second = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.False(second.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task UsesTheNextReferenceAfterCancellation()
    {
        var first = await _service.SubscribeAsync(_subscriber, "pro");
        _billing.SetState(first.Subscription.Id, "canceled");

        var second = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.True(second.Created);
        Assert.Equal($"{CustomerReference}:pro:2", second.Subscription.Reference);
    }

    [Fact]
    public async Task ReturnsTheSubscriptionAnotherInstanceCreatedFirst()
    {
        _billing.BeforeCreateSubscription = s => _billing.Add(s.CustomerId, s.PlanHandle, s.Reference);

        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.False(result.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task RecoversWhenTheCreateResponseIsLost()
    {
        _billing.LoseNextCreateResponse = true;

        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.Equal(result.Subscription.Id, Assert.Single(_billing.Subscriptions).Id);
    }

    [Fact]
    public async Task SkipsAReferenceHeldByASubscriptionMovedToAnotherPlan()
    {
        var customer = await _billing.CreateCustomerAsync(new NewBillingCustomer(CustomerReference, "A", "B", "a@b.c"));
        _billing.Add(customer.Id, "basic", $"{CustomerReference}:pro");

        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.Equal($"{CustomerReference}:pro:2", result.Subscription.Reference);
    }

    [Fact]
    public async Task ReusesTheCustomerCreatedByAConcurrentRequest()
    {
        _billing.LoseNextCustomerRace = true;

        await _service.SubscribeAsync(_subscriber, "pro");

        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
    }

    [Theory]
    [InlineData("missing", BillingErrorKind.PlanNotFound)]
    [InlineData("card", BillingErrorKind.PaymentMethodRequired)]
    public async Task CreatesNothingForAPlanThatCannotBeSubscribed(string plan, BillingErrorKind expected)
    {
        var exception = await Assert.ThrowsAsync<BillingException>(() => _service.SubscribeAsync(_subscriber, plan));

        Assert.Equal(expected, exception.Kind);
        Assert.Empty(_billing.Customers);
        Assert.Empty(_billing.Subscriptions);
    }

    [Fact]
    public async Task ListingDoesNotCreateACustomer()
    {
        Assert.Empty(await _service.ListSubscriptionsAsync(_subscriber));
        Assert.Empty(_billing.Customers);
    }
}
