using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private readonly Subscriber _subscriber = new("shopper@example.com", "shopper@example.com");
    private readonly FakeBillingGateway _gateway = new();
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _service = new SubscriptionService(_gateway);
    }

    [Fact]
    public async Task CreatesCustomerAndSubscription()
    {
        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.Equal("pro", result.Subscription.PlanHandle);
        Assert.Single(_gateway.Customers);
        Assert.Equal("shopper", _gateway.LastNewCustomer!.FirstName);
        Assert.Equal("shopper@example.com", _gateway.LastNewCustomer.Email);
    }

    [Fact]
    public async Task CreatesOneCustomerAndSubscriptionGivenConcurrentRequests()
    {
        // One service per request, as in the app.
        var results = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => new SubscriptionService(_gateway).SubscribeAsync(_subscriber, "pro")));

        Assert.Single(_gateway.Customers);
        Assert.Single(_gateway.Subscriptions);
        Assert.Single(results, r => r.Created);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
    }

    [Fact]
    public async Task TreatsUserNameAsCaseInsensitive()
    {
        await _service.SubscribeAsync(_subscriber, "pro");
        var result = await _service.SubscribeAsync(_subscriber with { UserName = "Shopper@Example.com" }, "pro");

        Assert.False(result.Created);
        Assert.Single(_gateway.Customers);
    }

    [Fact]
    public async Task ReturnsOtherRequestsRecordsGivenLostRaces()
    {
        var reference = SubscriptionService.GetCustomerReference(_subscriber);
        _gateway.BeforeCreateCustomer = () => _gateway.Customers.TryAdd(reference, new BillingCustomer(999, reference));
        _gateway.BeforeCreateSubscription = (_, plan, subscriptionReference) => _gateway.Add(subscriptionReference, plan);

        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.False(result.Created);
        Assert.Equal(999, Assert.Single(_gateway.Customers).Value.Id);
        Assert.Single(_gateway.Subscriptions);
    }

    [Fact]
    public async Task WaitsForSubscriptionAnotherRequestIsCreating()
    {
        _gateway.BeforeCreateSubscription = (customerId, plan, reference) =>
        {
            var pending = _gateway.Add(reference, plan, "pending");
            _ = Task.Delay(100).ContinueWith(task => _gateway.Subscriptions[reference] = pending with { State = "active" });
        };

        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.False(result.Created);
        Assert.Equal("active", result.Subscription.State);
    }

    [Fact]
    public async Task RecoversSubscriptionWhenAnswerWasLost()
    {
        _gateway.AfterCreateSubscription = () => throw new BillingUnavailableException("timeout");

        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.Single(_gateway.Subscriptions);
    }

    [Fact]
    public async Task ReportsOriginalFailureWhenNothingWasCreated()
    {
        _gateway.BeforeCreateSubscription = (_, _, _) => throw new BillingRejectedException(new[] { "Card declined." });

        var exception = await Assert.ThrowsAsync<BillingRejectedException>(() => _service.SubscribeAsync(_subscriber, "pro"));

        Assert.Equal("Card declined.", exception.Message);
    }

    [Theory]
    [InlineData("canceled", true)]
    [InlineData("expired", true)]
    [InlineData("failed_to_create", true)]
    [InlineData("trial_ended", true)]
    [InlineData("past_due", false)]
    [InlineData("unpaid", false)]
    [InlineData("on_hold", false)]
    [InlineData("some_future_state", false)]
    public async Task AllowsNewSubscriptionOnlyAfterPreviousOneEnded(string state, bool expectNew)
    {
        var first = (await _service.SubscribeAsync(_subscriber, "pro")).Subscription;
        _gateway.Subscriptions[first.Reference!] = first with { State = state };

        var result = await _service.SubscribeAsync(_subscriber, "pro");

        Assert.Equal(expectNew, result.Created);
        Assert.Equal(expectNew ? 2 : 1, _gateway.Subscriptions.Count);
    }

    [Fact]
    public async Task AllowsDifferentPlansAndKeepsUsersApart()
    {
        await _service.SubscribeAsync(_subscriber, "pro");
        await _service.SubscribeAsync(_subscriber, "basic");
        await _service.SubscribeAsync(new Subscriber("other@example.com", "other@example.com"), "pro");

        Assert.Equal(2, _gateway.Customers.Count);
        Assert.Equal(2, (await _service.ListSubscriptionsAsync(_subscriber)).Count);
    }

    [Fact]
    public async Task CreatesNothingGivenUnusablePlan()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _service.SubscribeAsync(_subscriber, "missing"));
        await Assert.ThrowsAsync<PaymentMethodRequiredException>(() => _service.SubscribeAsync(_subscriber, "card-only"));

        Assert.Empty(_gateway.Customers);
    }

    [Fact]
    public async Task ListsNothingForUserWithoutCustomer()
    {
        Assert.Empty(await _service.ListSubscriptionsAsync(_subscriber));
    }
}
