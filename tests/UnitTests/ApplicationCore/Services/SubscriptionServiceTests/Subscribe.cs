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
    private const string CustomerReference = "eshop:demouser@microsoft.com";

    private readonly Subscriber _subscriber = new("demouser@microsoft.com", "demouser@microsoft.com");
    private readonly InMemoryBillingGateway _gateway = new();
    private readonly IAppLogger<SubscriptionService> _logger = Substitute.For<IAppLogger<SubscriptionService>>();

    private SubscriptionService CreateService(IBillingGateway? gateway = null, KeyedAsyncLock? locks = null)
    {
        return new SubscriptionService(gateway ?? _gateway, locks ?? new KeyedAsyncLock(), _logger);
    }

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForNewSubscriber()
    {
        var result = await CreateService().SubscribeAsync(_subscriber, "eshop-pro");

        Assert.True(result.Created);
        Assert.Equal("eshop-pro", result.Subscription.PlanHandle);
        Assert.Equal(29900, result.Subscription.PriceInCents);
        Assert.Equal(SubscriptionStates.Active, result.Subscription.State);
        Assert.NotNull(result.Subscription.NextBillingAt);

        var customer = Assert.Single(_gateway.Customers);
        Assert.Equal(CustomerReference, customer.Reference);
        var subscription = Assert.Single(_gateway.Subscriptions);
        Assert.Equal(customer.Id, subscription.CustomerId);
        Assert.Equal($"{CustomerReference}:eshop-pro:1", subscription.Reference);
    }

    [Fact]
    public async Task NamesTheCustomerFromTheRequestOrFallsBackToTheEmail()
    {
        var gateway = Substitute.For<IBillingGateway>();
        gateway.ListPlansAsync(default).ReturnsForAnyArgs(_gateway.Plans);
        gateway.CreateCustomerAsync(default!, default).ReturnsForAnyArgs(new BillingCustomer(1, CustomerReference, "x"));
        gateway.ListCustomerSubscriptionsAsync(default, default).ReturnsForAnyArgs(Array.Empty<BillingSubscription>());
        gateway.CreateSubscriptionAsync(default!, default).ReturnsForAnyArgs(call =>
            new BillingSubscription(2, "active", call.Arg<NewBillingSubscription>().Reference, 1, null, "eshop-pro", null, null, null, null, null, null, null, null, null, null, null));
        var service = CreateService(gateway);

        await service.SubscribeAsync(_subscriber, "eshop-pro");
        await gateway.Received(1).CreateCustomerAsync(
            new NewBillingCustomer(CustomerReference, "demouser@microsoft.com", "demouser", SubscriptionService.FallbackLastName),
            Arg.Any<CancellationToken>());

        gateway.ClearReceivedCalls();
        await service.SubscribeAsync(_subscriber with { FirstName = " Demo ", LastName = "User" }, "eshop-pro");
        await gateway.Received(1).CreateCustomerAsync(
            new NewBillingCustomer(CustomerReference, "demouser@microsoft.com", "Demo", "User"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RepeatedSubscribeReturnsTheExistingSubscription()
    {
        var service = CreateService();
        var first = await service.SubscribeAsync(_subscriber, "eshop-pro");

        var second = await service.SubscribeAsync(_subscriber, "eshop-pro");

        Assert.True(first.Created);
        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_gateway.Customers);
        Assert.Single(_gateway.Subscriptions);
        Assert.Equal(1, _gateway.CountCalls(nameof(IBillingGateway.CreateCustomerAsync)));
        Assert.Equal(1, _gateway.CountCalls(nameof(IBillingGateway.CreateSubscriptionAsync)));
    }

    [Fact]
    public async Task IsIdempotentAcrossRestartsBecauseNothingIsRememberedLocally()
    {
        var first = await CreateService().SubscribeAsync(_subscriber, "eshop-pro");

        // A new service and lock table - as after a process restart - and a differently typed user name.
        var second = await CreateService().SubscribeAsync(_subscriber with { UserName = "DemoUser@Microsoft.com" }, "ESHOP-PRO");

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_gateway.Customers);
        Assert.Single(_gateway.Subscriptions);
    }

    [Fact]
    public async Task ConcurrentSubscribesCreateExactlyOneCustomerAndSubscription()
    {
        _gateway.CreateDelay = TimeSpan.FromMilliseconds(20);
        var service = CreateService();

        var results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => service.SubscribeAsync(_subscriber, "eshop-pro"))));

        Assert.Single(results, r => r.Created);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
        Assert.Single(_gateway.Customers);
        Assert.Single(_gateway.Subscriptions);
        Assert.Equal(1, _gateway.CountCalls(nameof(IBillingGateway.CreateSubscriptionAsync)));
    }

    [Fact]
    public async Task ConcurrentSubscribesOnDifferentInstancesAreSettledByTheBillingSystem()
    {
        // Separate lock tables model separate application instances: nothing but the
        // billing system's unique references stands between the two requests.
        _gateway.CreateDelay = TimeSpan.FromMilliseconds(50);
        var instances = Enumerable.Range(0, 6).Select(_ => CreateService(locks: new KeyedAsyncLock())).ToList();

        var results = await Task.WhenAll(instances.Select(s => Task.Run(() => s.SubscribeAsync(_subscriber, "eshop-pro"))));

        Assert.Single(results, r => r.Created);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
        Assert.Single(_gateway.Customers);
        Assert.Single(_gateway.Subscriptions);
    }

    [Fact]
    public async Task DifferentPlansAreSeparateSubscriptionsOfTheSameCustomer()
    {
        var service = CreateService();

        var pro = await service.SubscribeAsync(_subscriber, "eshop-pro");
        var basic = await service.SubscribeAsync(_subscriber, "basic-plan");

        Assert.True(pro.Created);
        Assert.True(basic.Created);
        Assert.NotEqual(pro.Subscription.Id, basic.Subscription.Id);
        Assert.Single(_gateway.Customers);
        Assert.Equal(2, _gateway.Subscriptions.Count);
    }

    [Fact]
    public async Task ResubscribesAfterTheSubscriptionEndedUsingTheNextGeneration()
    {
        var service = CreateService();
        var first = await service.SubscribeAsync(_subscriber, "eshop-pro");
        _gateway.Cancel(first.Subscription.Id);

        var second = await service.SubscribeAsync(_subscriber, "eshop-pro");

        Assert.True(second.Created);
        Assert.NotEqual(first.Subscription.Id, second.Subscription.Id);
        Assert.Equal($"{CustomerReference}:eshop-pro:2", second.Subscription.Reference);
        Assert.Single(_gateway.Customers);
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("trialing")]
    [InlineData("unpaid")]
    public async Task SubscriptionThatHasNotEndedBlocksASecondOne(string state)
    {
        var service = CreateService();
        var first = await service.SubscribeAsync(_subscriber, "eshop-pro");
        _gateway.Subscriptions[0] = _gateway.Subscriptions[0] with { State = state };

        var second = await service.SubscribeAsync(_subscriber, "eshop-pro");

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Equal(state, second.Subscription.State);
    }

    [Fact]
    public async Task UsesTheDefaultPlanWhenNoneIsRequested()
    {
        var result = await CreateService().SubscribeAsync(_subscriber, planHandle: null);

        Assert.Equal("eshop-pro", result.Subscription.PlanHandle);
    }

    [Fact]
    public async Task RequiresAPlanWhenThereIsNoDefault()
    {
        _gateway.Plans.Clear();
        _gateway.Plans.Add(InMemoryBillingGateway.Plan("a", 100));
        _gateway.Plans.Add(InMemoryBillingGateway.Plan("b", 200));

        var ex = await Assert.ThrowsAsync<BillingValidationException>(() => CreateService().SubscribeAsync(_subscriber, " "));

        Assert.Contains("planHandle is required", ex.Message);
        Assert.Contains("a, b", ex.Message);
        Assert.Empty(_gateway.Customers);
    }

    [Fact]
    public async Task RejectsAPlanThatIsNotOffered()
    {
        var ex = await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => CreateService().SubscribeAsync(_subscriber, "enterprise"));

        Assert.Contains("basic-plan, eshop-pro", ex.Message);
        Assert.Empty(_gateway.Customers);
        Assert.Empty(_gateway.Subscriptions);
    }

    [Fact]
    public async Task RejectsAPlanThatNeedsAPaymentMethodBeforeTouchingTheBillingSystem()
    {
        _gateway.Plans.Add(InMemoryBillingGateway.Plan("card-only", 500, requiresPaymentMethod: true));

        await Assert.ThrowsAsync<BillingValidationException>(() => CreateService().SubscribeAsync(_subscriber, "card-only"));

        Assert.Empty(_gateway.Customers);
        Assert.Empty(_gateway.Subscriptions);
    }

    [Fact]
    public async Task GenuineRejectionOfTheSubscriptionIsPassedOn()
    {
        var gateway = Substitute.For<IBillingGateway>();
        gateway.ListPlansAsync(default).ReturnsForAnyArgs(_gateway.Plans);
        gateway.FindCustomerByReferenceAsync(default!, default).ReturnsForAnyArgs(new BillingCustomer(1, CustomerReference, "x"));
        gateway.ListCustomerSubscriptionsAsync(default, default).ReturnsForAnyArgs(Array.Empty<BillingSubscription>());
        gateway.CreateSubscriptionAsync(default!, default).ThrowsAsyncForAnyArgs(new BillingValidationException("No payment method was on file."));
        gateway.FindSubscriptionByReferenceAsync(default!, default).ReturnsForAnyArgs((BillingSubscription?)null);

        var ex = await Assert.ThrowsAsync<BillingValidationException>(() => CreateService(gateway).SubscribeAsync(_subscriber, "eshop-pro"));

        Assert.Equal(new[] { "No payment method was on file." }, ex.Errors);
        await gateway.Received(1).FindSubscriptionByReferenceAsync($"{CustomerReference}:eshop-pro:1", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GenuineRejectionOfTheCustomerIsPassedOnAndNothingIsSubscribed()
    {
        var gateway = Substitute.For<IBillingGateway>();
        gateway.ListPlansAsync(default).ReturnsForAnyArgs(_gateway.Plans);
        gateway.FindCustomerByReferenceAsync(default!, default).ReturnsForAnyArgs((BillingCustomer?)null);
        gateway.CreateCustomerAsync(default!, default).ThrowsAsyncForAnyArgs(new BillingValidationException("Email address: is invalid."));

        await Assert.ThrowsAsync<BillingValidationException>(() => CreateService(gateway).SubscribeAsync(_subscriber, "eshop-pro"));

        await gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default!, default);
    }

    [Fact]
    public async Task RequiresAnEmailToOpenTheBillingCustomer()
    {
        await Assert.ThrowsAsync<BillingValidationException>(() => CreateService().SubscribeAsync(_subscriber with { Email = "" }, "eshop-pro"));

        Assert.Empty(_gateway.Customers);
    }

    [Fact]
    public async Task OutageIsNotMistakenForAConflict()
    {
        var gateway = Substitute.For<IBillingGateway>();
        gateway.ListPlansAsync(default).ReturnsForAnyArgs(_gateway.Plans);
        gateway.FindCustomerByReferenceAsync(default!, default).ReturnsForAnyArgs(new BillingCustomer(1, CustomerReference, "x"));
        gateway.ListCustomerSubscriptionsAsync(default, default).ReturnsForAnyArgs(Array.Empty<BillingSubscription>());
        gateway.CreateSubscriptionAsync(default!, default).ThrowsAsyncForAnyArgs(new BillingUnavailableException("down"));

        await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateService(gateway).SubscribeAsync(_subscriber, "eshop-pro"));

        await gateway.DidNotReceiveWithAnyArgs().FindSubscriptionByReferenceAsync(default!, default);
    }
}
