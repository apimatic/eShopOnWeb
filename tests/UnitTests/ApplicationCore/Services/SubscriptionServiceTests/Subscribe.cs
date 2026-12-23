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
    private const string PlanHandle = "pro-plan";
    private const long CustomerId = 501;

    private readonly SubscriptionBuyer _buyer = new("shopper@example.com", "shopper@example.com");
    private readonly ISubscriptionBillingGateway _gateway = Substitute.For<ISubscriptionBillingGateway>();
    private readonly IAppLogger<SubscriptionService> _logger = Substitute.For<IAppLogger<SubscriptionService>>();
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _service = new SubscriptionService(_gateway, new KeyedAsyncLock(), _logger);

        _gateway.FindPlanAsync(PlanHandle, Arg.Any<CancellationToken>())
            .Returns(new SubscriptionPlan { Handle = PlanHandle, Name = "Pro", PriceInCents = 29900 });
        _gateway.ListCustomerSubscriptionsAsync(CustomerId, Arg.Any<CancellationToken>())
            .Returns(Array.Empty<BillingSubscription>());
        _gateway.CreateSubscriptionAsync(Arg.Any<NewBillingSubscription>(), Arg.Any<CancellationToken>())
            .Returns(call => Subscription(900, "active", reference: call.Arg<NewBillingSubscription>().Reference));
    }

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForNewBuyer()
    {
        _gateway.FindCustomerByReferenceAsync(_buyer.BuyerId, Arg.Any<CancellationToken>())
            .Returns((BillingCustomer?)null);
        _gateway.CreateCustomerAsync(Arg.Any<NewBillingCustomer>(), Arg.Any<CancellationToken>())
            .Returns(new BillingCustomer(CustomerId, _buyer.BuyerId, _buyer.Email));

        var result = await _service.SubscribeAsync(_buyer, PlanHandle);

        Assert.True(result.Created);
        Assert.Equal(900, result.Subscription.Id);
        // The buyer id is the customer reference; with no name on the account, one is derived.
        await _gateway.Received(1).CreateCustomerAsync(
            new NewBillingCustomer("shopper@example.com", "shopper@example.com", "shopper", SubscriptionService.DefaultLastName),
            Arg.Any<CancellationToken>());
        await _gateway.Received(1).CreateSubscriptionAsync(
            new NewBillingSubscription(CustomerId, PlanHandle, $"eshop:{CustomerId}:{PlanHandle}:0"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UsesSuppliedBillingNameWhenCreatingCustomer()
    {
        var buyer = _buyer with { FirstName = " Ada ", LastName = "Lovelace" };
        _gateway.FindCustomerByReferenceAsync(buyer.BuyerId, Arg.Any<CancellationToken>())
            .Returns((BillingCustomer?)null);
        _gateway.CreateCustomerAsync(Arg.Any<NewBillingCustomer>(), Arg.Any<CancellationToken>())
            .Returns(new BillingCustomer(CustomerId, buyer.BuyerId, buyer.Email));

        await _service.SubscribeAsync(buyer, PlanHandle);

        await _gateway.Received(1).CreateCustomerAsync(
            Arg.Is<NewBillingCustomer>(c => c.FirstName == "Ada" && c.LastName == "Lovelace"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReusesExistingCustomer()
    {
        GivenExistingCustomer();

        var result = await _service.SubscribeAsync(_buyer, PlanHandle);

        Assert.True(result.Created);
        await _gateway.DidNotReceive().CreateCustomerAsync(Arg.Any<NewBillingCustomer>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReturnsExistingLiveSubscriptionInsteadOfCreatingAnother()
    {
        GivenExistingCustomer();
        var existing = Subscription(77, "active");
        _gateway.ListCustomerSubscriptionsAsync(CustomerId, Arg.Any<CancellationToken>())
            .Returns(new[] { existing });

        var result = await _service.SubscribeAsync(_buyer, PlanHandle);

        Assert.False(result.Created);
        Assert.Same(existing, result.Subscription);
        await _gateway.DidNotReceive().CreateSubscriptionAsync(Arg.Any<NewBillingSubscription>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("trialing")]
    [InlineData("some_future_state")]
    public async Task TreatsNonEndedStatesAsAlreadySubscribed(string state)
    {
        GivenExistingCustomer();
        _gateway.ListCustomerSubscriptionsAsync(CustomerId, Arg.Any<CancellationToken>())
            .Returns(new[] { Subscription(77, state) });

        var result = await _service.SubscribeAsync(_buyer, PlanHandle);

        Assert.False(result.Created);
        Assert.Equal(state, result.Subscription.State);
    }

    [Fact]
    public async Task IgnoresSubscriptionsToOtherPlans()
    {
        GivenExistingCustomer();
        _gateway.ListCustomerSubscriptionsAsync(CustomerId, Arg.Any<CancellationToken>())
            .Returns(new[] { Subscription(77, "active", planHandle: "other-plan") });

        var result = await _service.SubscribeAsync(_buyer, PlanHandle);

        Assert.True(result.Created);
    }

    [Fact]
    public async Task SubscribesAgainWithFreshReferenceAfterPreviousSubscriptionEnded()
    {
        GivenExistingCustomer();
        _gateway.ListCustomerSubscriptionsAsync(CustomerId, Arg.Any<CancellationToken>())
            .Returns(new[] { Subscription(41, "canceled"), Subscription(77, "expired") });

        var result = await _service.SubscribeAsync(_buyer, PlanHandle);

        Assert.True(result.Created);
        await _gateway.Received(1).CreateSubscriptionAsync(
            new NewBillingSubscription(CustomerId, PlanHandle, $"eshop:{CustomerId}:{PlanHandle}:77"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AdoptsCustomerCreatedByConcurrentRequest()
    {
        // First lookup misses, our create loses the race on the unique reference, second lookup hits.
        _gateway.FindCustomerByReferenceAsync(_buyer.BuyerId, Arg.Any<CancellationToken>())
            .Returns((BillingCustomer?)null, new BillingCustomer(CustomerId, _buyer.BuyerId, _buyer.Email));
        _gateway.CreateCustomerAsync(Arg.Any<NewBillingCustomer>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new BillingRequestRejectedException("Reference: must be unique - that value has been taken."));

        var result = await _service.SubscribeAsync(_buyer, PlanHandle);

        Assert.True(result.Created);
        await _gateway.Received(1).CreateSubscriptionAsync(
            Arg.Is<NewBillingSubscription>(s => s.CustomerId == CustomerId), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AdoptsSubscriptionCreatedByConcurrentRequest()
    {
        GivenExistingCustomer();
        var winner = Subscription(88, "active");
        _gateway.CreateSubscriptionAsync(Arg.Any<NewBillingSubscription>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new BillingRequestRejectedException("Reference: must be unique - that value has been taken."));
        _gateway.FindSubscriptionByReferenceAsync($"eshop:{CustomerId}:{PlanHandle}:0", Arg.Any<CancellationToken>())
            .Returns(winner);

        var result = await _service.SubscribeAsync(_buyer, PlanHandle);

        Assert.False(result.Created);
        Assert.Same(winner, result.Subscription);
    }

    [Fact]
    public async Task PropagatesRejectionWhenNoSubscriptionOwnsTheReference()
    {
        GivenExistingCustomer();
        _gateway.CreateSubscriptionAsync(Arg.Any<NewBillingSubscription>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new BillingRequestRejectedException("No payment method was on file for the $299.00 balance"));
        _gateway.FindSubscriptionByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((BillingSubscription?)null);

        var exception = await Assert.ThrowsAsync<BillingRequestRejectedException>(
            () => _service.SubscribeAsync(_buyer, PlanHandle));

        Assert.Contains("No payment method", exception.Message);
    }

    [Fact]
    public async Task ThrowsWhenPlanIsNotOffered()
    {
        _gateway.FindPlanAsync("unknown", Arg.Any<CancellationToken>()).Returns((SubscriptionPlan?)null);

        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _service.SubscribeAsync(_buyer, "unknown"));

        await _gateway.DidNotReceive().CreateCustomerAsync(Arg.Any<NewBillingCustomer>(), Arg.Any<CancellationToken>());
        await _gateway.DidNotReceive().CreateSubscriptionAsync(Arg.Any<NewBillingSubscription>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RefusesPlanThatRequiresAPaymentMethod()
    {
        _gateway.FindPlanAsync(PlanHandle, Arg.Any<CancellationToken>())
            .Returns(new SubscriptionPlan { Handle = PlanHandle, Name = "Pro", RequiresPaymentMethod = true });

        await Assert.ThrowsAsync<BillingRequestRejectedException>(() => _service.SubscribeAsync(_buyer, PlanHandle));

        await _gateway.DidNotReceive().CreateCustomerAsync(Arg.Any<NewBillingCustomer>(), Arg.Any<CancellationToken>());
        await _gateway.DidNotReceive().CreateSubscriptionAsync(Arg.Any<NewBillingSubscription>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ConcurrentRequestsForTheSameBuyerCreateExactlyOneSubscription()
    {
        var gateway = new InMemoryBillingGateway(PlanHandle);
        var service = new SubscriptionService(gateway, new KeyedAsyncLock(), _logger);

        // Differently-cased buyer ids are the same shopper and must share one lock.
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(i =>
            Task.Run(() => service.SubscribeAsync(
                _buyer with { BuyerId = i % 2 == 0 ? "shopper@example.com" : "Shopper@Example.com" }, PlanHandle))));

        Assert.Equal(1, results.Count(r => r.Created));
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
        Assert.Equal(1, gateway.CustomersCreated);
        Assert.Equal(1, gateway.SubscriptionsCreated);
    }

    private void GivenExistingCustomer()
        => _gateway.FindCustomerByReferenceAsync(_buyer.BuyerId, Arg.Any<CancellationToken>())
            .Returns(new BillingCustomer(CustomerId, _buyer.BuyerId, _buyer.Email));

    private static BillingSubscription Subscription(long id, string state, string planHandle = PlanHandle, string? reference = null)
        => new()
        {
            Id = id,
            State = state,
            CustomerId = CustomerId,
            PlanHandle = planHandle,
            Reference = reference,
            CreatedAt = DateTimeOffset.UnixEpoch.AddDays(id)
        };

    /// <summary>
    /// A gateway with no uniqueness guarantees of its own and a deliberate delay between "check"
    /// and "create": any duplicate it ends up holding is a failure of the service's serialisation.
    /// </summary>
    private sealed class InMemoryBillingGateway : ISubscriptionBillingGateway
    {
        private readonly string _planHandle;
        private readonly List<BillingCustomer> _customers = new();
        private readonly List<BillingSubscription> _subscriptions = new();

        public InMemoryBillingGateway(string planHandle) => _planHandle = planHandle;

        public int CustomersCreated => _customers.Count;
        public int SubscriptionsCreated => _subscriptions.Count;

        public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SubscriptionPlan>>(new[] { new SubscriptionPlan { Handle = _planHandle, Name = "Pro" } });

        public Task<SubscriptionPlan?> FindPlanAsync(string planHandle, CancellationToken cancellationToken = default)
            => Task.FromResult<SubscriptionPlan?>(new SubscriptionPlan { Handle = _planHandle, Name = "Pro" });

        public async Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
        {
            await Task.Delay(5, cancellationToken);
            lock (_customers)
            {
                return _customers.FirstOrDefault(c => string.Equals(c.Reference, reference, StringComparison.OrdinalIgnoreCase));
            }
        }

        public async Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(5, cancellationToken);
            lock (_customers)
            {
                var created = new BillingCustomer(_customers.Count + 1, customer.Reference, customer.Email);
                _customers.Add(created);
                return created;
            }
        }

        public async Task<IReadOnlyList<BillingSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
        {
            await Task.Delay(5, cancellationToken);
            lock (_subscriptions)
            {
                return _subscriptions.Where(s => s.CustomerId == customerId).ToList();
            }
        }

        public Task<BillingSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
            => Task.FromResult<BillingSubscription?>(null);

        public async Task<BillingSubscription> CreateSubscriptionAsync(NewBillingSubscription subscription, CancellationToken cancellationToken = default)
        {
            await Task.Delay(5, cancellationToken);
            lock (_subscriptions)
            {
                var created = new BillingSubscription
                {
                    Id = _subscriptions.Count + 1,
                    State = "active",
                    CustomerId = subscription.CustomerId,
                    PlanHandle = subscription.PlanHandle,
                    Reference = subscription.Reference
                };
                _subscriptions.Add(created);
                return created;
            }
        }
    }
}
