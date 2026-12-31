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
    private const long CustomerId = 42;
    private const string Plan = "gold";

    private readonly Subscriber _subscriber = new("shopper@example.com", "shopper@example.com");
    private readonly IBillingGateway _gateway = Substitute.For<IBillingGateway>();
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _service = new SubscriptionService(_gateway, Substitute.For<IAppLogger<SubscriptionService>>());

        _gateway.ListPlansAsync(default).ReturnsForAnyArgs(new[]
        {
            new SubscriptionPlan { Handle = Plan, Name = "Gold" },
            new SubscriptionPlan { Handle = "card-only", Name = "Card only", RequiresPaymentMethod = true }
        });
        _gateway.FindCustomerAsync(_subscriber.BillingReference, Arg.Any<CancellationToken>()).Returns(CustomerId);
        GivenSubscriptions();
        _gateway.CreateSubscriptionAsync(default, default!, default!).ReturnsForAnyArgs(
            call => Subscription(call.ArgAt<string>(1), "active", call.ArgAt<string>(2)));
    }

    private string Reference(int number) => $"{_subscriber.BillingReference}-{Plan}-{number}";

    private static PlanSubscription Subscription(string plan, string state, string? reference = null)
        => new() { Id = 7, PlanHandle = plan, State = state, Reference = reference };

    private void GivenSubscriptions(params PlanSubscription[] subscriptions)
        => _gateway.ListSubscriptionsAsync(CustomerId, Arg.Any<CancellationToken>()).Returns(subscriptions);

    private void GivenCreateSubscriptionFails(Exception exception)
        => _gateway.CreateSubscriptionAsync(default, default!, default!).ThrowsAsyncForAnyArgs(exception);

    private Task AssertNothingCreated()
        => _gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!);

    [Fact]
    public async Task CreatesSubscriptionForExistingCustomer()
    {
        var result = await _service.SubscribeAsync(_subscriber, Plan);

        Assert.True(result.Created);
        await _gateway.Received(1).CreateSubscriptionAsync(CustomerId, Plan, Reference(1), Arg.Any<CancellationToken>());
        await _gateway.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!);
    }

    [Fact]
    public async Task CreatesCustomerWhenThereIsNone()
    {
        _gateway.FindCustomerAsync(default!).ReturnsForAnyArgs((long?)null);
        _gateway.CreateCustomerAsync(_subscriber, Arg.Any<CancellationToken>()).Returns(CustomerId);

        var result = await _service.SubscribeAsync(_subscriber, Plan);

        Assert.True(result.Created);
    }

    [Fact]
    public async Task UsesCustomerOfConcurrentRequestWhenCreationIsRefused()
    {
        _gateway.FindCustomerAsync(default!).ReturnsForAnyArgs(null, CustomerId);
        _gateway.CreateCustomerAsync(default!).ThrowsAsyncForAnyArgs(new BillingRejectedException("taken"));

        var result = await _service.SubscribeAsync(_subscriber, Plan);

        Assert.True(result.Created);
    }

    [Theory]
    [InlineData("active")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("a_state_we_have_never_heard_of")]
    public async Task ReturnsExistingSubscriptionThatHasNotEnded(string state)
    {
        var existing = Subscription(Plan, state);
        GivenSubscriptions(existing);

        var result = await _service.SubscribeAsync(_subscriber, Plan);

        Assert.False(result.Created);
        Assert.Same(existing, result.Subscription);
        await AssertNothingCreated();
    }

    [Fact]
    public async Task AllowsSubscribingAgainUnderNewReferenceAfterSubscriptionEnded()
    {
        GivenSubscriptions(Subscription(Plan, "canceled", Reference(1)), Subscription(Plan, "expired", Reference(2)));

        var result = await _service.SubscribeAsync(_subscriber, Plan);

        Assert.True(result.Created);
        Assert.Equal(Reference(3), result.Subscription.Reference);
    }

    [Fact]
    public async Task AllowsSubscribingToAnotherPlan()
    {
        GivenSubscriptions(Subscription("silver", "active"));

        Assert.True((await _service.SubscribeAsync(_subscriber, Plan)).Created);
    }

    [Fact]
    public async Task ReturnsSubscriptionOfConcurrentRequestWhenCreationIsRefused()
    {
        GivenCreateSubscriptionFails(new BillingRejectedException("taken"));
        _gateway.FindSubscriptionAsync(Reference(1), Arg.Any<CancellationToken>()).Returns(Subscription(Plan, "active", Reference(1)));

        var result = await _service.SubscribeAsync(_subscriber, Plan);

        Assert.False(result.Created);
        Assert.Equal(Reference(1), result.Subscription.Reference);
    }

    [Fact]
    public async Task KeepsLookingForSubscriptionWhenOutcomeIsUnknown()
    {
        GivenCreateSubscriptionFails(new BillingUnavailableException("500"));
        _gateway.FindSubscriptionAsync(default!).ReturnsForAnyArgs(null, Subscription(Plan, "active", Reference(1)));

        var result = await _service.SubscribeAsync(_subscriber, Plan);

        Assert.Equal(Reference(1), result.Subscription.Reference);
    }

    [Fact]
    public async Task WaitsForSubscriptionOfConcurrentRequestToBeComplete()
    {
        GivenCreateSubscriptionFails(new BillingRejectedException("taken"));
        _gateway.FindSubscriptionAsync(default!).ReturnsForAnyArgs(
            Subscription(Plan, "pending", Reference(1)), Subscription(Plan, "active", Reference(1)));

        var result = await _service.SubscribeAsync(_subscriber, Plan);

        Assert.Equal("active", result.Subscription.State);
    }

    [Fact]
    public async Task ReportsFailureWhenListedSubscriptionIsNotCreatedAfterAll()
    {
        GivenSubscriptions(Subscription(Plan, "pending", Reference(1)));
        _gateway.FindSubscriptionAsync(default!).ReturnsForAnyArgs((PlanSubscription?)null);

        await Assert.ThrowsAsync<BillingUnavailableException>(() => _service.SubscribeAsync(_subscriber, Plan));

        await AssertNothingCreated();
    }

    [Fact]
    public async Task ReportsOriginalFailureWhenNothingWasCreated()
    {
        GivenCreateSubscriptionFails(new BillingRejectedException("no thanks"));
        _gateway.FindSubscriptionAsync(default!).ReturnsForAnyArgs((PlanSubscription?)null);

        var exception = await Assert.ThrowsAsync<BillingRejectedException>(() => _service.SubscribeAsync(_subscriber, Plan));

        Assert.Equal("no thanks", exception.Message);
    }

    [Theory]
    [InlineData("nope")]
    [InlineData("GOLD")]
    public async Task RefusesPlanThatIsNotOffered(string planHandle)
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _service.SubscribeAsync(_subscriber, planHandle));

        await _gateway.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!);
        await AssertNothingCreated();
    }

    [Fact]
    public async Task RefusesPlanThatRequiresPaymentMethod()
    {
        await Assert.ThrowsAsync<BillingRejectedException>(() => _service.SubscribeAsync(_subscriber, "card-only"));

        await _gateway.DidNotReceiveWithAnyArgs().FindCustomerAsync(default!);
        await AssertNothingCreated();
    }

    [Fact]
    public async Task ListsNothingForShopperWithoutCustomer()
    {
        _gateway.FindCustomerAsync(default!).ReturnsForAnyArgs((long?)null);

        Assert.Empty(await _service.ListSubscriptionsAsync(_subscriber));
    }
}
