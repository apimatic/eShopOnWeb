using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private readonly Subscriber _subscriber = new("shopper@example.com");
    private readonly FakeBillingGateway _gateway = new();
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _service = new SubscriptionService(_gateway, Substitute.For<IAppLogger<SubscriptionService>>());
    }

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForNewShopper()
    {
        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.Equal("pro", result.Subscription.PlanHandle);
        Assert.Equal(_subscriber.Reference, Assert.Single(_gateway.Customers).Key);
        Assert.Single(_gateway.Subscriptions);
    }

    [Fact]
    public async Task ReturnsExistingSubscriptionWhenRepeated()
    {
        var first = await _service.SubscribeAsync(_subscriber, "pro");
        var second = await _service.SubscribeAsync(new Subscriber("SHOPPER@example.com"), "pro");

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_gateway.Customers);
        Assert.Single(_gateway.Subscriptions);
    }

    [Fact]
    public async Task CreatesOnlyOneWhenRequestsAreConcurrent()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => _service.SubscribeAsync(_subscriber, "pro")));

        Assert.Single(results, r => r.Created);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
        Assert.Single(_gateway.Customers);
        Assert.Single(_gateway.Subscriptions);
    }

    [Fact]
    public async Task AdoptsRecordsCreatedMeanwhileByAnotherServer()
    {
        _gateway.BeforeCreateCustomer = () => _gateway.Customers.TryAdd(_subscriber.Reference, 42);
        _gateway.BeforeCreateSubscription = reference => _gateway.Add("pro", reference, "active");

        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.False(result.Created);
        Assert.Equal(42, Assert.Single(_gateway.Customers).Value);
        Assert.Equal(Assert.Single(_gateway.Subscriptions).Id, result.Subscription.Id);
    }

    [Fact]
    public async Task RecoversWhenCreateResponsesAreLost()
    {
        _gateway.LoseCreateResponses = true;

        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.Equal(Assert.Single(_gateway.Subscriptions).Id, result.Subscription.Id);
    }

    [Fact]
    public async Task PropagatesFailureWhenNothingWasCreated()
    {
        _gateway.CreateFailure = new BillingUnavailableException();

        await Assert.ThrowsAsync<BillingUnavailableException>(() => _service.SubscribeAsync(_subscriber, "pro"));

        Assert.Empty(_gateway.Subscriptions);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    [InlineData("trial_ended")]
    [InlineData("failed_to_create")]
    public async Task CreatesNewSubscriptionWhenEarlierOneHasEnded(string endedState)
    {
        _gateway.Add("pro", $"{_subscriber.Reference}:pro:1", endedState);

        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.Equal($"{_subscriber.Reference}:pro:2", result.Subscription.Reference);
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("unpaid")]
    [InlineData("on_hold")]
    [InlineData("suspended")]
    [InlineData("pending")]
    public async Task DoesNotDuplicateSubscriptionThatCanStillBill(string state)
    {
        var existing = _gateway.Add("pro", null, state);

        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.False(result.Created);
        Assert.Equal(existing.Id, result.Subscription.Id);
    }

    [Fact]
    public async Task WaitsForSubscriptionStillBeingSetUp()
    {
        var pending = _gateway.Add("pro", $"{_subscriber.Reference}:pro:1", "pending");

        var subscribing = _service.SubscribeAsync(_subscriber, "pro");
        await Task.Delay(200);
        lock (_gateway) _gateway.Subscriptions[0] = pending with { State = "active" };
        var result = await subscribing;

        Assert.False(result.Created);
        Assert.Equal("active", result.Subscription.State);
    }

    [Fact]
    public async Task AllowsHoldingDifferentPlans()
    {
        await _service.SubscribeAsync(_subscriber, "pro");
        var result = await _service.SubscribeAsync(_subscriber, "basic");

        Assert.True(result.Created);
        Assert.Equal(2, _gateway.Subscriptions.Count);
        Assert.Single(_gateway.Customers);
    }

    [Fact]
    public async Task RejectsUnavailablePlansWithoutCreatingAnything()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _service.SubscribeAsync(_subscriber, "nope"));
        await Assert.ThrowsAsync<PaymentMethodRequiredException>(() => _service.SubscribeAsync(_subscriber, "card-only"));

        Assert.Empty(_gateway.Customers);
    }

    [Fact]
    public async Task ListsCurrentSubscriptionsBeforeEndedOnes()
    {
        var now = DateTimeOffset.UtcNow;
        _gateway.Customers[_subscriber.Reference] = 1;
        _gateway.Add("ended", null, "canceled", now);
        _gateway.Add("older", null, "active", now.AddDays(-2));
        _gateway.Add("newer", null, "active", now.AddDays(-1));

        var subscriptions = await _service.ListSubscriptionsAsync(_subscriber);

        Assert.Equal(new[] { "newer", "older", "ended" }, subscriptions.Select(s => s.PlanHandle));
        Assert.Empty(await _service.ListSubscriptionsAsync(new Subscriber("stranger@example.com")));
    }

    [Fact]
    public void NextBillingDateIsOnlyReportedWhenBillingIsDue()
    {
        var next = DateTimeOffset.UtcNow;
        var active = new CustomerSubscription { Id = 1, State = "active", NextAssessmentAt = next };

        Assert.Equal(next, active.NextBillingDate);
        Assert.Null((active with { State = "canceled" }).NextBillingDate);
        Assert.Null((active with { CancelAtEndOfPeriod = true }).NextBillingDate);
    }
}
