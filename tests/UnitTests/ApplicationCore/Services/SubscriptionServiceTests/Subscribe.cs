using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private const string Plan = "gold";
    private const string FirstReference = "eshop:7:gold:1";

    private readonly IBillingGateway _gateway = Substitute.For<IBillingGateway>();
    private readonly Subscriber _subscriber = new("Jo@Example.com", "jo@example.com");
    private readonly BillingCustomer _customer = new(7, "jo@example.com");
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _service = new SubscriptionService(_gateway, Substitute.For<IAppLogger<SubscriptionService>>())
        {
            PendingPollInterval = TimeSpan.Zero
        };

        _gateway.ListPlansAsync().Returns(new[] { new SubscriptionPlan(Plan, "Gold", null, 10m, "USD", 1, "month") });
        _gateway.FindCustomerAsync("jo@example.com").Returns(_customer);
        _gateway.ListSubscriptionsAsync(7).Returns(Array.Empty<CustomerSubscription>());
        _gateway.CreateSubscriptionAsync(7, Plan, Arg.Any<string>())
            .Returns(call => Subscription(call.ArgAt<string>(2), "active"));
    }

    private static CustomerSubscription Subscription(string? reference, string state, string planHandle = Plan) =>
        new(1, reference, planHandle, "Gold", 10m, "USD", 1, "month", state, DateTimeOffset.UtcNow.AddMonths(1), DateTimeOffset.UtcNow, false);

    [Fact]
    public async Task ThrowsWithoutCreatingACustomerGivenUnknownPlan()
    {
        await Assert.ThrowsAsync<PlanNotFoundException>(() => _service.SubscribeAsync(_subscriber, "nope"));

        await _gateway.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!);
    }

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForNewShopper()
    {
        _gateway.FindCustomerAsync("jo@example.com").Returns((BillingCustomer?)null);
        _gateway.CreateCustomerAsync(_subscriber).Returns(_customer);

        var result = await _service.SubscribeAsync(_subscriber, Plan);

        Assert.True(result.Created);
        Assert.Equal(FirstReference, result.Subscription.Reference);
    }

    [Fact]
    public async Task UsesTheOtherRequestsCustomerWhenCreatingLosesARace()
    {
        _gateway.FindCustomerAsync("jo@example.com").Returns((BillingCustomer?)null, _customer);
        _gateway.CreateCustomerAsync(_subscriber).ThrowsAsync(new BillingRejectedException(new[] { "taken" }));

        var result = await _service.SubscribeAsync(_subscriber, Plan);

        Assert.True(result.Created);
    }

    [Theory]
    [InlineData("active")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    public async Task ReturnsExistingSubscriptionThatHasNotEnded(string state)
    {
        var existing = Subscription(FirstReference, state);
        _gateway.ListSubscriptionsAsync(7).Returns(new[] { existing });

        var result = await _service.SubscribeAsync(_subscriber, Plan);

        Assert.False(result.Created);
        Assert.Same(existing, result.Subscription);
        await _gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!);
    }

    [Fact]
    public async Task UsesANewReferenceAfterCancellation()
    {
        _gateway.ListSubscriptionsAsync(7).Returns(new[] { Subscription(FirstReference, "canceled") });

        var result = await _service.SubscribeAsync(_subscriber, Plan);

        Assert.True(result.Created);
        Assert.Equal("eshop:7:gold:2", result.Subscription.Reference);
    }

    [Fact]
    public async Task SkipsReferenceHeldByASubscriptionSinceMovedToAnotherPlan()
    {
        _gateway.ListSubscriptionsAsync(7).Returns(new[] { Subscription(FirstReference, "active", planHandle: "silver") });

        var result = await _service.SubscribeAsync(_subscriber, Plan);

        Assert.Equal("eshop:7:gold:2", result.Subscription.Reference);
    }

    [Fact]
    public async Task WaitsForTheOtherRequestsSubscriptionWhenCreatingLosesARace()
    {
        _gateway.CreateSubscriptionAsync(7, Plan, FirstReference).ThrowsAsync(new BillingRejectedException(new[] { "taken" }));
        _gateway.FindSubscriptionAsync(FirstReference)
            .Returns(Subscription(FirstReference, "pending"), Subscription(FirstReference, "pending"), Subscription(FirstReference, "active"));

        var result = await _service.SubscribeAsync(_subscriber, Plan);

        Assert.False(result.Created);
        Assert.Equal("active", result.Subscription.State);
    }

    [Fact]
    public async Task ThrowsWhenTheOtherRequestsPendingSubscriptionFails()
    {
        _gateway.CreateSubscriptionAsync(7, Plan, FirstReference).ThrowsAsync(new BillingRejectedException(new[] { "taken" }));
        _gateway.FindSubscriptionAsync(FirstReference).Returns(Subscription(FirstReference, "pending"), (CustomerSubscription?)null);

        await Assert.ThrowsAsync<BillingRejectedException>(() => _service.SubscribeAsync(_subscriber, Plan));
    }

    [Fact]
    public async Task RecoversSubscriptionWhenTheResponseWasLost()
    {
        _gateway.CreateSubscriptionAsync(7, Plan, FirstReference).ThrowsAsync(new BillingUnavailableException("timeout"));
        _gateway.FindSubscriptionAsync(FirstReference).Returns(Subscription(FirstReference, "active"));

        var result = await _service.SubscribeAsync(_subscriber, Plan);

        Assert.Equal("active", result.Subscription.State);
    }

    [Fact]
    public async Task ReportsTheRejectionWhenNothingWasCreated()
    {
        _gateway.CreateSubscriptionAsync(7, Plan, FirstReference).ThrowsAsync(new BillingRejectedException(new[] { "Card needed" }));
        _gateway.FindSubscriptionAsync(FirstReference).Returns((CustomerSubscription?)null);

        var exception = await Assert.ThrowsAsync<BillingRejectedException>(() => _service.SubscribeAsync(_subscriber, Plan));

        Assert.Equal("Card needed", exception.Message);
    }

    [Theory]
    [InlineData("canceled", false)]
    [InlineData("active", true)]
    public void HasNoNextBillingDateOnceNothingMoreIsDue(string state, bool cancelAtEndOfPeriod)
    {
        var subscription = Subscription(FirstReference, state) with { CancelAtEndOfPeriod = cancelAtEndOfPeriod };

        Assert.Null(subscription.NextBillingDate);
    }
}
