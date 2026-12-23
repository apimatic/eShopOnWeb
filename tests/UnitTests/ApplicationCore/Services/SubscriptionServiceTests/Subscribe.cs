using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe : SubscriptionServiceTestBase
{
    [Fact]
    public async Task CreatesCustomerAndSubscriptionForFirstTimeSubscriber()
    {
        Gateway.FindCustomerByReferenceAsync(UserName, default).ReturnsForAnyArgs((BillingCustomer?)null);
        Gateway.CreateCustomerAsync(default!, default).ReturnsForAnyArgs(new BillingCustomer(CustomerId, UserName));
        Gateway.ListCustomerSubscriptionsAsync(CustomerId, default).ReturnsForAnyArgs(Array.Empty<CustomerSubscription>());
        var created = Subscription(900, "pro", "active", "eshop-4242-pro-1");
        Gateway.CreateSubscriptionAsync(default!, default).ReturnsForAnyArgs(created);

        var result = await Service.SubscribeAsync(UserName, "pro");

        Assert.True(result.Created);
        Assert.Same(created, result.Subscription);
        await Gateway.Received(1).CreateCustomerAsync(
            new NewBillingCustomer(UserName, UserName, "demouser", "(eShopOnWeb)"), Arg.Any<CancellationToken>());
        await Gateway.Received(1).CreateSubscriptionAsync(
            new NewSubscription(CustomerId, "pro", "eshop-4242-pro-1"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReusesExistingCustomer()
    {
        GivenExistingCustomer();
        Gateway.CreateSubscriptionAsync(default!, default).ReturnsForAnyArgs(Subscription(900, "pro", "active"));

        await Service.SubscribeAsync(UserName, "pro");

        await Gateway.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default);
        await Gateway.Received(1).FindCustomerByReferenceAsync(UserName, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("active")]
    [InlineData("trialing")]
    [InlineData("past_due")]
    [InlineData("unpaid")]
    [InlineData("on_hold")]
    [InlineData("a_state_added_by_the_provider_later")]
    public async Task ReturnsExistingSubscriptionWhenOneHasNotEnded(string state)
    {
        var existing = Subscription(900, "pro", state, "eshop-4242-pro-1");
        GivenExistingCustomer(existing);

        var result = await Service.SubscribeAsync(UserName, "pro");

        Assert.False(result.Created);
        Assert.Same(existing, result.Subscription);
        await Gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default!, default);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    [InlineData("trial_ended")]
    [InlineData("failed_to_create")]
    public async Task CreatesNewSubscriptionWithNextReferenceWhenPreviousOnesEnded(string endedState)
    {
        GivenExistingCustomer(
            Subscription(900, "pro", endedState, "eshop-4242-pro-1", createdDaysAgo: 60),
            Subscription(901, "pro", endedState, "eshop-4242-pro-2", createdDaysAgo: 30));
        Gateway.CreateSubscriptionAsync(default!, default).ReturnsForAnyArgs(Subscription(902, "pro", "active"));

        var result = await Service.SubscribeAsync(UserName, "pro");

        Assert.True(result.Created);
        await Gateway.Received(1).CreateSubscriptionAsync(
            new NewSubscription(CustomerId, "pro", "eshop-4242-pro-3"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubscribingToAnotherPlanCreatesSeparateSubscription()
    {
        GivenExistingCustomer(Subscription(900, "basic", "active", "eshop-4242-basic-1"));
        Gateway.CreateSubscriptionAsync(default!, default).ReturnsForAnyArgs(Subscription(901, "pro", "active"));

        var result = await Service.SubscribeAsync(UserName, "pro");

        Assert.True(result.Created);
        await Gateway.Received(1).CreateSubscriptionAsync(
            new NewSubscription(CustomerId, "pro", "eshop-4242-pro-1"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MatchesPlanHandleIgnoringCaseAndWhitespace()
    {
        GivenExistingCustomer();
        Gateway.CreateSubscriptionAsync(default!, default).ReturnsForAnyArgs(Subscription(900, "pro", "active"));

        await Service.SubscribeAsync(UserName, "  PRO ");

        await Gateway.Received(1).CreateSubscriptionAsync(
            new NewSubscription(CustomerId, "pro", "eshop-4242-pro-1"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReturnsSubscriptionCreatedConcurrentlyWhenProviderRejectsDuplicateReference()
    {
        // Another instance won the race between our "list" and our "create".
        GivenExistingCustomer();
        Gateway.CreateSubscriptionAsync(default!, default)
            .ThrowsAsyncForAnyArgs(new BillingRequestRejectedException(new[] { "Reference: must be unique - that value has been taken." }));
        var winner = Subscription(900, "pro", "active", "eshop-4242-pro-1");
        Gateway.FindSubscriptionByReferenceAsync("eshop-4242-pro-1", Arg.Any<CancellationToken>()).Returns(winner);

        var result = await Service.SubscribeAsync(UserName, "pro");

        Assert.False(result.Created);
        Assert.Same(winner, result.Subscription);
    }

    [Fact]
    public async Task PassesOnRejectionWhenNoSubscriptionHoldsTheReference()
    {
        GivenExistingCustomer();
        var rejection = new BillingRequestRejectedException(new[] { "No payment method was on file for the $299.00 balance" });
        Gateway.CreateSubscriptionAsync(default!, default).ThrowsAsyncForAnyArgs(rejection);
        Gateway.FindSubscriptionByReferenceAsync(default!, default).ReturnsForAnyArgs((CustomerSubscription?)null);

        var thrown = await Assert.ThrowsAsync<BillingRequestRejectedException>(() => Service.SubscribeAsync(UserName, "pro"));

        Assert.Same(rejection, thrown);
    }

    [Fact]
    public async Task PassesOnRejectionWhenReferenceBelongsToAnotherCustomer()
    {
        GivenExistingCustomer();
        Gateway.CreateSubscriptionAsync(default!, default)
            .ThrowsAsyncForAnyArgs(new BillingRequestRejectedException(new[] { "Reference: must be unique - that value has been taken." }));
        Gateway.FindSubscriptionByReferenceAsync(default!, default)
            .ReturnsForAnyArgs(Subscription(900, "pro", "active", "eshop-4242-pro-1") with { CustomerId = 9999 });

        await Assert.ThrowsAsync<BillingRequestRejectedException>(() => Service.SubscribeAsync(UserName, "pro"));
    }

    [Fact]
    public async Task UsesCustomerCreatedConcurrentlyWhenProviderRejectsDuplicateCustomer()
    {
        Gateway.FindCustomerByReferenceAsync(UserName, Arg.Any<CancellationToken>())
            .Returns((BillingCustomer?)null, new BillingCustomer(CustomerId, UserName));
        Gateway.CreateCustomerAsync(default!, default)
            .ThrowsAsyncForAnyArgs(new BillingRequestRejectedException(new[] { "Reference: must be unique - that value has been taken." }));
        Gateway.ListCustomerSubscriptionsAsync(CustomerId, default).ReturnsForAnyArgs(Array.Empty<CustomerSubscription>());
        Gateway.CreateSubscriptionAsync(default!, default).ReturnsForAnyArgs(Subscription(900, "pro", "active"));

        var result = await Service.SubscribeAsync(UserName, "pro");

        Assert.True(result.Created);
        await Gateway.Received(1).CreateSubscriptionAsync(
            new NewSubscription(CustomerId, "pro", "eshop-4242-pro-1"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ThrowsPlanNotFoundWithoutTouchingCustomersForUnknownPlan()
    {
        var thrown = await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => Service.SubscribeAsync(UserName, "enterprise"));

        Assert.Equal("enterprise", thrown.PlanHandle);
        await Gateway.DidNotReceiveWithAnyArgs().FindCustomerByReferenceAsync(default!, default);
        await Gateway.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default);
        await Gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default!, default);
    }

    [Fact]
    public async Task ThrowsSubscriberNotFoundForUnknownUser()
    {
        await Assert.ThrowsAsync<SubscriberNotFoundException>(() => Service.SubscribeAsync("ghost@example.com", "pro"));

        await Gateway.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default);
    }

    [Fact]
    public async Task UsesCanonicalBuyerIdAsCustomerReferenceWhateverCasingTheTokenCarries()
    {
        Directory.FindByUserNameAsync("DemoUser@Microsoft.com").Returns(new Subscriber(UserName, UserName));
        GivenExistingCustomer(Subscription(900, "pro", "active"));

        await Service.SubscribeAsync("DemoUser@Microsoft.com", "pro");

        await Gateway.Received(1).FindCustomerByReferenceAsync(UserName, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ConcurrentRequestsForTheSameSubscriberCreateOneCustomerAndOneSubscription()
    {
        var provider = new InMemoryBillingGateway(ProPlan, BasicPlan);
        var service = new SubscriptionService(provider, Directory, new KeyedAsyncLock(), Substitute.For<IAppLogger<SubscriptionService>>());

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => service.SubscribeAsync(UserName, "pro"))));

        Assert.Equal(1, provider.CustomersCreated);
        Assert.Equal(1, provider.SubscriptionsCreated);
        Assert.Single(results, r => r.Created);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
    }

    /// <summary>
    /// A billing provider that yields on every call, so unsynchronised callers would interleave
    /// between "look up" and "create".
    /// </summary>
    private sealed class InMemoryBillingGateway : ISubscriptionBillingGateway
    {
        private readonly IReadOnlyList<SubscriptionPlan> _plans;
        private readonly List<BillingCustomer> _customers = new();
        private readonly List<CustomerSubscription> _subscriptions = new();

        public InMemoryBillingGateway(params SubscriptionPlan[] plans)
        {
            _plans = plans;
        }

        public int CustomersCreated { get; private set; }
        public int SubscriptionsCreated { get; private set; }

        public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
        {
            await Task.Delay(5, cancellationToken);
            return _plans;
        }

        public async Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
        {
            await Task.Delay(5, cancellationToken);
            lock (_customers)
            {
                return _customers.FirstOrDefault(c => c.Reference == reference);
            }
        }

        public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(5, cancellationToken);
            lock (_customers)
            {
                var created = new BillingCustomer(100 + _customers.Count, customer.Reference);
                _customers.Add(created);
                CustomersCreated++;
                return created;
            }
        }

        public async Task<IReadOnlyList<CustomerSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
        {
            await Task.Delay(5, cancellationToken);
            lock (_subscriptions)
            {
                return _subscriptions.Where(s => s.CustomerId == customerId).ToList();
            }
        }

        public async Task<CustomerSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
        {
            await Task.Delay(5, cancellationToken);
            lock (_subscriptions)
            {
                return _subscriptions.FirstOrDefault(s => s.Reference == reference);
            }
        }

        public async Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription, CancellationToken cancellationToken = default)
        {
            await Task.Delay(5, cancellationToken);
            lock (_subscriptions)
            {
                var created = new CustomerSubscription
                {
                    Id = 500 + _subscriptions.Count,
                    State = "active",
                    Reference = subscription.Reference,
                    CustomerId = subscription.CustomerId,
                    PlanHandle = subscription.PlanHandle,
                    CreatedAt = DateTimeOffset.UtcNow
                };
                _subscriptions.Add(created);
                SubscriptionsCreated++;
                return created;
            }
        }
    }
}
