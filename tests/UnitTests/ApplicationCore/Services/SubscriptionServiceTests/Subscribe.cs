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
    private const string CustomerReference = "eshoponweb:jane@example.com";
    private readonly Subscriber _subscriber = new("Jane@Example.com", "jane@example.com");
    private readonly BillingCustomer _customer = new(7, CustomerReference);
    private readonly IBillingGateway _gateway = Substitute.For<IBillingGateway>();
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _service = new SubscriptionService(_gateway, Substitute.For<IAppLogger<SubscriptionService>>())
        {
            ReconcileDelays = new[] { TimeSpan.Zero, TimeSpan.Zero }
        };
        _gateway.ListPlansAsync().Returns(new[] { new SubscriptionPlan { Handle = Plan, Name = "Gold", Price = 10 } });
        _gateway.FindCustomerAsync(CustomerReference).Returns(_customer);
        _gateway.ListSubscriptionsAsync(7).Returns(Array.Empty<PlanSubscription>());
        _gateway.CreateSubscriptionAsync(7, Plan, Arg.Any<string>()).Returns(call => Subscription("active", call.ArgAt<string>(2)));
    }

    private static PlanSubscription Subscription(string state, string? reference = null, string plan = Plan) =>
        new() { Id = 1, State = state, Reference = reference, PlanHandle = plan };

    [Fact]
    public async Task CreatesCustomerOnlyWhenMissing()
    {
        _gateway.FindCustomerAsync(CustomerReference).Returns((BillingCustomer?)null);
        _gateway.CreateCustomerAsync(_subscriber).Returns(_customer);

        var result = await _service.SubscribeAsync(_subscriber, Plan);

        Assert.True(result.Created);
        Assert.Equal($"{CustomerReference}:{Plan}:1", result.Subscription.Reference);
        await _gateway.Received(1).CreateCustomerAsync(_subscriber);

        _gateway.FindCustomerAsync(CustomerReference).Returns(_customer);
        await _service.SubscribeAsync(_subscriber, Plan);
        await _gateway.Received(1).CreateCustomerAsync(_subscriber);
    }

    [Theory]
    [InlineData("active")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("a_state_added_later")]
    public async Task ReturnsExistingSubscriptionThatHasNotEnded(string state)
    {
        _gateway.ListSubscriptionsAsync(7).Returns(new[] { Subscription("canceled"), Subscription(state, "made elsewhere") });

        var result = await _service.SubscribeAsync(_subscriber, Plan);

        Assert.False(result.Created);
        Assert.Equal(state, result.Subscription.State);
        await _gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!);
    }

    [Fact]
    public async Task UsesNewReferenceAfterPreviousSubscriptionEnded()
    {
        // The first one is no longer listed, so counting would produce a reference that is already taken.
        _gateway.ListSubscriptionsAsync(7).Returns(new[]
        {
            Subscription("canceled", $"{CustomerReference}:{Plan}:2"), Subscription("active", $"{CustomerReference}:silver:9", "silver")
        });

        var result = await _service.SubscribeAsync(_subscriber, Plan);

        Assert.True(result.Created);
        Assert.Equal($"{CustomerReference}:{Plan}:3", result.Subscription.Reference);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReturnsSubscriptionFoundByReferenceWhenCreationFails(bool outcomeUnknown)
    {
        Exception failure = outcomeUnknown ? new BillingUnavailableException("timeout", true) : new BillingRejectedException("Reference: taken");
        _gateway.CreateSubscriptionAsync(7, Plan, Arg.Any<string>()).ThrowsAsync(failure);
        var found = Subscription("active");
        if (outcomeUnknown)
        {
            _gateway.FindSubscriptionAsync($"{CustomerReference}:{Plan}:1").Returns(null, found);
        }
        else
        {
            _gateway.FindSubscriptionAsync($"{CustomerReference}:{Plan}:1").Returns(found);
        }

        var result = await _service.SubscribeAsync(_subscriber, Plan);

        Assert.Same(found, result.Subscription);
        Assert.False(result.Created);
    }

    [Fact]
    public async Task WaitsForSignupInProgress()
    {
        _gateway.ListSubscriptionsAsync(7).Returns(new[] { Subscription("pending", "ref") });
        _gateway.FindSubscriptionAsync("ref").Returns(Subscription("pending", "ref"), Subscription("active", "ref"));

        var result = await _service.SubscribeAsync(_subscriber, Plan);

        Assert.Equal("active", result.Subscription.State);

        _gateway.FindSubscriptionAsync("ref").Returns((PlanSubscription?)null);
        await Assert.ThrowsAsync<BillingUnavailableException>(() => _service.SubscribeAsync(_subscriber, Plan));
    }

    [Fact]
    public async Task RethrowsWhenCreationFailedAndNothingIsFound()
    {
        _gateway.FindSubscriptionAsync(default!).ReturnsForAnyArgs((PlanSubscription?)null);

        _gateway.CreateSubscriptionAsync(7, Plan, Arg.Any<string>()).ThrowsAsync(new BillingUnavailableException("timeout", true));
        await Assert.ThrowsAsync<BillingUnavailableException>(() => _service.SubscribeAsync(_subscriber, Plan));

        _gateway.CreateSubscriptionAsync(7, Plan, Arg.Any<string>()).ThrowsAsync(new BillingRejectedException("no"));
        await Assert.ThrowsAsync<BillingRejectedException>(() => _service.SubscribeAsync(_subscriber, Plan));
    }

    [Fact]
    public async Task RefusesUnknownPlanAndPlanRequiringPaymentMethod()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _service.SubscribeAsync(_subscriber, "nope"));

        _gateway.ListPlansAsync().Returns(new[] { new SubscriptionPlan { Handle = Plan, Name = "Gold", RequiresPaymentMethod = true } });
        await Assert.ThrowsAsync<BillingRejectedException>(() => _service.SubscribeAsync(_subscriber, Plan));

        await _gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!);
    }

    [Theory]
    [InlineData("active", false, true)]
    [InlineData("past_due", false, true)]
    [InlineData("active", true, false)]
    [InlineData("canceled", false, false)]
    [InlineData("on_hold", false, false)]
    public void NextBillingDateIsOnlySetWhenBillingWillHappen(string state, bool cancelAtEndOfPeriod, bool expected)
    {
        var subscription = Subscription(state) with { CancelAtEndOfPeriod = cancelAtEndOfPeriod, NextAssessmentAt = DateTimeOffset.UtcNow };

        Assert.Equal(expected, subscription.NextBillingDate.HasValue);
    }
}
