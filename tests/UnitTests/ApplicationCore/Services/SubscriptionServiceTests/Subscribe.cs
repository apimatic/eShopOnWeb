using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private static readonly Subscriber Shopper = new("shopper@example.com", "shopper@example.com", "shopper", "Shopper");

    private readonly IBillingGateway _billing = Substitute.For<IBillingGateway>();
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _service = new SubscriptionService(_billing, new SubscriberLock(), Substitute.For<IAppLogger<SubscriptionService>>());
        _billing.ListPlansAsync(default).ReturnsForAnyArgs(new[]
        {
            Plan("pro", requiresPaymentMethod: false),
            Plan("card-only", requiresPaymentMethod: true)
        });
        _billing.FindCustomerAsync(Shopper.Reference, default).ReturnsForAnyArgs(new BillingCustomer(7, Shopper.Reference));
        _billing.ListSubscriptionsAsync(7, default).ReturnsForAnyArgs(Array.Empty<CustomerSubscription>());
        _billing.CreateSubscriptionAsync(default!, default).ReturnsForAnyArgs(Subscription(1, "active"));
    }

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForNewShopper()
    {
        _billing.FindCustomerAsync(Shopper.Reference, default).ReturnsForAnyArgs((BillingCustomer?)null);
        _billing.CreateCustomerAsync(Shopper, default).ReturnsForAnyArgs(new BillingCustomer(7, Shopper.Reference));

        var result = await _service.SubscribeAsync(Shopper, "pro");

        Assert.True(result.Created);
        await _billing.Received(1).CreateCustomerAsync(Shopper, Arg.Any<CancellationToken>());
        await _billing.Received(1).CreateSubscriptionAsync(
            new NewSubscription(7, "pro", "shopper@example.com:pro:0"), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("active")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    public async Task ReturnsExistingSubscriptionThatHasNotEnded(string state)
    {
        _billing.ListSubscriptionsAsync(7, default).ReturnsForAnyArgs(new[] { Subscription(3, state) });

        var result = await _service.SubscribeAsync(Shopper, "pro");

        Assert.False(result.Created);
        Assert.Equal(3, result.Subscription.Id);
        await _billing.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default!, default);
    }

    [Fact]
    public async Task SubscribesAgainAfterCancellationWithTheNextReference()
    {
        _billing.ListSubscriptionsAsync(7, default).ReturnsForAnyArgs(new[] { Subscription(3, "canceled") });

        var result = await _service.SubscribeAsync(Shopper, "pro");

        Assert.True(result.Created);
        await _billing.Received(1).CreateSubscriptionAsync(
            new NewSubscription(7, "pro", "shopper@example.com:pro:1"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ConcurrentRequestsCreateOneSubscription()
    {
        var created = new List<CustomerSubscription>();
        _billing.ListSubscriptionsAsync(7, default).ReturnsForAnyArgs(_ => created.ToArray());
        _billing.CreateSubscriptionAsync(default!, default).ReturnsForAnyArgs(async _ =>
        {
            await Task.Delay(50);
            var subscription = Subscription(1, "active");
            created.Add(subscription);
            return subscription;
        });

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => _service.SubscribeAsync(Shopper, "pro")));

        Assert.Single(created);
        Assert.Single(results, r => r.Created);
    }

    [Fact]
    public async Task UsesTheCustomerCreatedByAnotherRequest()
    {
        _billing.FindCustomerAsync(Shopper.Reference, default)
            .ReturnsForAnyArgs((BillingCustomer?)null, new BillingCustomer(7, Shopper.Reference));
        _billing.CreateCustomerAsync(Shopper, default)
            .ThrowsAsyncForAnyArgs(new BillingRejectedException(new[] { "Reference: must be unique." }));

        var result = await _service.SubscribeAsync(Shopper, "pro");

        Assert.True(result.Created);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecoversSubscriptionWhenTheCreateFails(bool responseLost)
    {
        BillingException failure = responseLost
            ? new BillingUnavailableException("timeout")
            : new BillingRejectedException(new[] { "Reference: must be unique." });
        _billing.CreateSubscriptionAsync(default!, default).ThrowsAsyncForAnyArgs(failure);
        _billing.FindSubscriptionAsync("shopper@example.com:pro:0", default).ReturnsForAnyArgs(Subscription(9, "active"));

        var result = await _service.SubscribeAsync(Shopper, "pro");

        Assert.Equal(9, result.Subscription.Id);
        Assert.Equal(responseLost, result.Created);
    }

    [Fact]
    public async Task ReportsTheRejectionWhenNothingWasCreated()
    {
        _billing.CreateSubscriptionAsync(default!, default)
            .ThrowsAsyncForAnyArgs(new BillingRejectedException(new[] { "No." }));

        await Assert.ThrowsAsync<BillingRejectedException>(() => _service.SubscribeAsync(Shopper, "pro"));
    }

    [Fact]
    public async Task RefusesUnknownPlanWithoutTouchingTheCustomer()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _service.SubscribeAsync(Shopper, "nope"));
        await _billing.DidNotReceiveWithAnyArgs().FindCustomerAsync(default!, default);
    }

    [Fact]
    public async Task RefusesPlanThatNeedsAPaymentMethod()
    {
        await Assert.ThrowsAsync<PaymentMethodRequiredException>(() => _service.SubscribeAsync(Shopper, "card-only"));
        await _billing.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default!, default);
    }

    [Fact]
    public async Task ListingDoesNotCreateACustomer()
    {
        _billing.FindCustomerAsync(Shopper.Reference, default).ReturnsForAnyArgs((BillingCustomer?)null);

        Assert.Empty(await _service.ListSubscriptionsAsync(Shopper));
        await _billing.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default);
    }

    private static SubscriptionPlan Plan(string handle, bool requiresPaymentMethod) =>
        new(handle, handle, null, 29900, "USD", 1, "month", requiresPaymentMethod);

    private static CustomerSubscription Subscription(int id, string state) =>
        new(id, 7, "pro", "Pro", 29900, "USD", 1, "month", state, null, "remittance", false, DateTimeOffset.UtcNow);
}
