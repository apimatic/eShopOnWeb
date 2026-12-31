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
    private const long CustomerId = 7;
    private readonly ISubscriptionBillingGateway _billing = Substitute.For<ISubscriptionBillingGateway>();
    private readonly SubscriptionService _service;
    private readonly List<string> _references = new();

    public Subscribe()
    {
        var subscribers = Substitute.For<ISubscriberDirectory>();
        subscribers.FindAsync("user").Returns(new Subscriber("USER", "user@example.com"));
        _billing.ListPlansAsync(default).ReturnsForAnyArgs(new[] { new SubscriptionPlan("pro", "Pro", null, 100, "USD", 1, "month", 0, false) });
        _billing.FindCustomerAsync(default!, default).ReturnsForAnyArgs(CustomerId);
        _billing.ListSubscriptionsAsync(default, default).ReturnsForAnyArgs(Array.Empty<Subscription>());
        _service = new SubscriptionService(_billing, subscribers, Substitute.For<IAppLogger<SubscriptionService>>());
    }

    private static Subscription Sub(long id, string state, string? reference = null, string plan = "pro")
        => new(id, reference, plan, plan, 100, "USD", 1, "month", state, false, null, null, null);

    private void OnCreate(Func<string, Subscription> create)
        => _billing.CreateSubscriptionAsync(default, default!, default!, default).ReturnsForAnyArgs(call =>
        {
            _references.Add(call.ArgAt<string>(2));
            return create(call.ArgAt<string>(2));
        });

    [Theory]
    [InlineData("active")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("some_future_state")]
    public async Task ReturnsExistingSubscriptionUnlessItEnded(string state)
    {
        _billing.ListSubscriptionsAsync(CustomerId, default).Returns(new[] { Sub(1, "active", plan: "other"), Sub(2, state) });

        var result = await _service.SubscribeAsync("user", "pro");

        Assert.False(result.Created);
        Assert.Equal(2, result.Subscription.Id);
        await _billing.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!, default);
    }

    [Fact]
    public async Task ReturnsWinnerOfRaceEvenWhenItBecomesVisibleLate()
    {
        OnCreate(_ => throw new BillingRejectedException(new[] { "taken" }, referenceTaken: true));
        _billing.FindSubscriptionAsync(default!, default).ReturnsForAnyArgs(null, Sub(5, "pending"), Sub(5, "active"));

        var result = await _service.SubscribeAsync("user", "pro");

        Assert.False(result.Created);
        Assert.Equal("active", result.Subscription.State);
    }

    [Fact]
    public async Task WaitsForSignupInProgressToComplete()
    {
        _billing.ListSubscriptionsAsync(CustomerId, default).Returns(new[] { Sub(5, "pending", "ref") });
        _billing.FindSubscriptionAsync("ref", default).ReturnsForAnyArgs(Sub(5, "active", "ref"));

        var result = await _service.SubscribeAsync("user", "pro");

        Assert.False(result.Created);
        Assert.Equal("active", result.Subscription.State);
    }

    [Fact]
    public async Task StartsOverWhenSignupInProgressFails()
    {
        _billing.ListSubscriptionsAsync(CustomerId, default).Returns(new[] { Sub(5, "pending", "ref") }, new[] { Sub(5, "failed_to_create", "ref") });
        _billing.FindSubscriptionAsync("ref", default).ReturnsForAnyArgs(Sub(5, "failed_to_create", "ref"));
        OnCreate(reference => Sub(6, "active", reference));

        var result = await _service.SubscribeAsync("user", "pro");

        Assert.True(result.Created);
        Assert.Equal(6, result.Subscription.Id);
    }

    [Fact]
    public async Task MovesPastReferencesHeldByEndedSubscriptions()
    {
        OnCreate(reference => Sub(1, "active", reference));
        await _service.SubscribeAsync("user", "pro");
        var first = _references.Single();
        Assert.EndsWith("-pro-1", first);

        // Number 1 has been purged from the billing system; number 9 is still there.
        _billing.ListSubscriptionsAsync(CustomerId, default).Returns(new[] { Sub(2, "canceled", first[..^1] + "9") });
        var result = await _service.SubscribeAsync("user", "pro");

        Assert.True(result.Created);
        Assert.Equal(first[..^1] + "10", _references.Last());
    }

    [Fact]
    public async Task SurfacesGenuineRejection()
    {
        OnCreate(_ => throw new BillingRejectedException(new[] { "account blocked" }, referenceTaken: false));
        _billing.FindSubscriptionAsync(default!, default).ReturnsForAnyArgs((Subscription?)null);

        await Assert.ThrowsAsync<BillingRejectedException>(() => _service.SubscribeAsync("user", "pro"));
        Assert.Single(_references);
    }

    [Fact]
    public async Task UsesCustomerCreatedByConcurrentRequest()
    {
        _billing.FindCustomerAsync(default!, default).ReturnsForAnyArgs(null, CustomerId);
        _billing.CreateCustomerAsync(default!, default!, default).ThrowsAsyncForAnyArgs(new BillingRejectedException(new[] { "taken" }, referenceTaken: true));
        OnCreate(reference => Sub(1, "active", reference));

        await _service.SubscribeAsync("user", "pro");

        await _billing.Received().CreateSubscriptionAsync(CustomerId, "pro", Arg.Any<string>(), Arg.Any<CancellationToken>());
    }
}
