using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private static readonly Subscriber _shopper = new("Shopper@Example.com", "shopper@example.com");

    private readonly FakeBillingGateway _billing = new();
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _service = new SubscriptionService(_billing, new SubscriptionRequestCoordinator(TimeProvider.System),
            Substitute.For<IAppLogger<SubscriptionService>>())
        {
            DuplicateLookupDelay = TimeSpan.Zero
        };
    }

    [Fact]
    public async Task CreatesCustomerAndSubscriptionOnce()
    {
        var first = await _service.SubscribeAsync(_shopper, "pro");
        var second = await _service.SubscribeAsync(_shopper, "PRO");

        Assert.True(first.Created);
        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Equal("shopper@example.com", Assert.Single(_billing.Customers).Reference);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task ConcurrentRequestsCreateOneSubscription()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => Task.Run(() => _service.SubscribeAsync(_shopper, "pro"))));

        Assert.Single(results, r => r.Created);
        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    [InlineData("trial_ended")]
    public async Task SubscribesAgainAfterTheSubscriptionEnded(string state)
    {
        _billing.Customers.Add(new BillingCustomer(1, _shopper.CustomerReference));
        _billing.Add("pro", state);

        var result = await _service.SubscribeAsync(_shopper, "pro");

        Assert.True(result.Created);
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("some_future_state")]
    public async Task DoesNotBillTwiceWhileTheSubscriptionIsNotEnded(string state)
    {
        _billing.Customers.Add(new BillingCustomer(1, _shopper.CustomerReference));
        _billing.Add("pro", state);

        var result = await _service.SubscribeAsync(_shopper, "pro");

        Assert.False(result.Created);
    }

    [Fact]
    public async Task RejectsUnknownPlanWithoutCreatingAnything()
    {
        var ex = await Assert.ThrowsAsync<BillingException>(() => _service.SubscribeAsync(_shopper, "nope"));

        Assert.Equal(BillingErrorKind.PlanNotFound, ex.Kind);
        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task RejectsPlanNeedingACardWithoutCreatingAnything()
    {
        var ex = await Assert.ThrowsAsync<BillingException>(() => _service.SubscribeAsync(_shopper, "card"));

        Assert.Equal(BillingErrorKind.PaymentMethodRequired, ex.Kind);
        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task ReturnsTheSubscriptionMadeByAnotherInstance()
    {
        _billing.CreateFailures.Enqueue(plan =>
        {
            _billing.Add(plan, "active");
            return new BillingException(BillingErrorKind.DuplicateSubmission, "duplicate");
        });

        var result = await _service.SubscribeAsync(_shopper, "pro");

        Assert.False(result.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task ReportsInProgressWhenADuplicateNeverAppears()
    {
        _billing.CreateFailures.Enqueue(_ => new BillingException(BillingErrorKind.DuplicateSubmission, "duplicate"));

        var ex = await Assert.ThrowsAsync<BillingException>(() => _service.SubscribeAsync(_shopper, "pro"));

        Assert.Equal(BillingErrorKind.InProgress, ex.Kind);
    }

    [Fact]
    public async Task RecoversWhenTheResponseIsLostButTheSubscriptionExists()
    {
        _billing.CreateFailures.Enqueue(plan =>
        {
            _billing.Add(plan, "active");
            return new BillingException(BillingErrorKind.Unavailable, "timeout") { OutcomeUnknown = true };
        });

        var result = await _service.SubscribeAsync(_shopper, "pro");

        Assert.True(result.Created);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task UsesANewTokenOnlyAfterADefiniteRejection()
    {
        _billing.CreateFailures.Enqueue(_ => new BillingException(BillingErrorKind.Unavailable, "timeout") { OutcomeUnknown = true });
        _billing.CreateFailures.Enqueue(_ => new BillingException(BillingErrorKind.Rejected, "rejected"));

        await Assert.ThrowsAsync<BillingException>(() => _service.SubscribeAsync(_shopper, "pro"));
        await Assert.ThrowsAsync<BillingException>(() => _service.SubscribeAsync(_shopper, "pro"));
        await _service.SubscribeAsync(_shopper, "pro");

        Assert.Equal(_billing.Tokens[0], _billing.Tokens[1]);
        Assert.NotEqual(_billing.Tokens[1], _billing.Tokens[2]);
    }
}
