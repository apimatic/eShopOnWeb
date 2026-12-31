using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private const long CustomerId = 42;
    private readonly IBillingGateway _billing = Substitute.For<IBillingGateway>();
    private readonly IShopperAccountLookup _shoppers = Substitute.For<IShopperAccountLookup>();
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _shoppers.FindByUserNameAsync(Arg.Any<string>()).Returns(new ShopperAccount("Shopper@Example.com", "shopper@example.com"));
        _billing.GetPlansAsync(default).ReturnsForAnyArgs(new[] { new SubscriptionPlan("gold", "Gold", null, 10m, "USD", 1, "month", false) });
        _billing.FindCustomerAsync(default!, default).ReturnsForAnyArgs(CustomerId);
        _billing.GetCustomerSubscriptionsAsync(default, default).ReturnsForAnyArgs(Array.Empty<Subscription>());
        _service = new SubscriptionService(_billing, _shoppers, Substitute.For<IAppLogger<SubscriptionService>>());
    }

    [Theory]
    [InlineData("active")]
    [InlineData("trialing")]
    [InlineData("past_due")]
    [InlineData("unpaid")]
    [InlineData("on_hold")]
    [InlineData("a_state_added_later")]
    public async Task ReturnsHeldSubscriptionInsteadOfCreating(string state)
    {
        var held = new Subscription { Id = 7, State = state, PlanHandle = "gold" };
        _billing.GetCustomerSubscriptionsAsync(CustomerId, default).ReturnsForAnyArgs(new[] { held });

        var result = await _service.SubscribeAsync("shopper", "gold");

        Assert.False(result.Created);
        Assert.Same(held, result.Subscription);
        await _billing.DidNotReceiveWithAnyArgs().TryCreateSubscriptionAsync(default, default!, default!, default);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    [InlineData("trial_ended")]
    [InlineData("failed_to_create")]
    public async Task UsesNextReferenceAfterSubscriptionEnded(string state)
    {
        var references = new List<string>();
        _billing.TryCreateSubscriptionAsync(CustomerId, "gold", Arg.Do<string>(references.Add), Arg.Any<CancellationToken>())
            .Returns(call => new Subscription { Id = 1, State = "active", PlanHandle = "gold", Reference = call.ArgAt<string>(2) });

        var first = await _service.SubscribeAsync("shopper", "gold");
        _billing.GetCustomerSubscriptionsAsync(CustomerId, default).ReturnsForAnyArgs(new[] { first.Subscription with { State = state } });
        var second = await _service.SubscribeAsync("shopper", "gold");

        Assert.True(second.Created);
        Assert.EndsWith("-gold-1", references[0]);
        Assert.EndsWith("-gold-2", references[1]);
    }

    [Fact]
    public async Task WaitsForSubscriptionCreatedByConcurrentRequest()
    {
        var winner = new Subscription { Id = 9, State = "active", PlanHandle = "gold" };
        _billing.TryCreateSubscriptionAsync(default, default!, default!, default).ReturnsForAnyArgs((Subscription?)null);
        _billing.FindSubscriptionAsync(default!, default).ReturnsForAnyArgs(null, winner with { State = "pending" }, winner);

        var result = await _service.SubscribeAsync("shopper", "gold");

        Assert.False(result.Created);
        Assert.Same(winner, result.Subscription);
    }

    [Fact]
    public async Task WaitsForHeldSubscriptionThatIsStillBeingCreated()
    {
        var settled = new Subscription { Id = 9, State = "active", PlanHandle = "gold", Reference = "ref-1" };
        _billing.GetCustomerSubscriptionsAsync(CustomerId, default).ReturnsForAnyArgs(new[] { settled with { State = "pending" } });
        _billing.FindSubscriptionAsync("ref-1", Arg.Any<CancellationToken>()).Returns(settled);

        var result = await _service.SubscribeAsync("shopper", "gold");

        Assert.False(result.Created);
        Assert.Same(settled, result.Subscription);
    }

    [Fact]
    public async Task UsesCustomerCreatedByConcurrentRequest()
    {
        _billing.FindCustomerAsync(default!, default).ReturnsForAnyArgs((long?)null, CustomerId);
        _billing.TryCreateCustomerAsync(default!, default).ReturnsForAnyArgs((long?)null);
        _billing.TryCreateSubscriptionAsync(CustomerId, "gold", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new Subscription { Id = 1, State = "active" });

        Assert.True((await _service.SubscribeAsync("shopper", "gold")).Created);
    }

    [Fact]
    public async Task IdentifiesCustomerRegardlessOfUserNameCasingAndWithoutExposingEmail()
    {
        var references = new List<string>();
        _billing.FindCustomerAsync(Arg.Do<string>(references.Add), Arg.Any<CancellationToken>()).Returns(CustomerId);

        await _service.GetSubscriptionsAsync("shopper");
        _shoppers.FindByUserNameAsync(Arg.Any<string>()).Returns(new ShopperAccount("shopper@example.com", "shopper@example.com"));
        await _service.GetSubscriptionsAsync("shopper");

        Assert.Equal(references[0], references[1]);
        Assert.DoesNotContain("example", references[0]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("deleted-user")]
    public async Task ThrowsWhenUserHasNoAccount(string? userName)
    {
        _shoppers.FindByUserNameAsync(Arg.Any<string>()).Returns((ShopperAccount?)null);

        await Assert.ThrowsAsync<ShopperNotFoundException>(() => _service.SubscribeAsync(userName, "gold"));
        await Assert.ThrowsAsync<ShopperNotFoundException>(() => _service.GetSubscriptionsAsync(userName));
    }
}
