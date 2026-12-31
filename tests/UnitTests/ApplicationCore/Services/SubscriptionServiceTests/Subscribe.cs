using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private const string UserName = "shopper@example.com";
    private const int CustomerId = 42;

    private readonly IBillingGateway _billing = Substitute.For<IBillingGateway>();
    private readonly ISubscriberDirectory _subscribers = Substitute.For<ISubscriberDirectory>();
    private readonly List<CustomerSubscription> _subscriptions = new();
    private readonly Subscriber _subscriber = new(UserName, UserName, "Shopper", "Test");
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _subscribers.FindByUserNameAsync(UserName).Returns(_subscriber);
        _billing.ListPlansAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            new SubscriptionPlan("pro", "Pro", null, 29900, 1, "month", false),
            new SubscriptionPlan("basic", "Basic", null, 2900, 1, "month", false),
            new SubscriptionPlan("card-only", "Card only", null, 100, 1, "month", true)
        });
        _billing.FindCustomerAsync(UserName, Arg.Any<CancellationToken>()).Returns(new BillingCustomer(CustomerId));
        _billing.ListSubscriptionsAsync(CustomerId, Arg.Any<CancellationToken>())
            .Returns(_ => _subscriptions.ToArray());

        _service = new SubscriptionService(_billing, _subscribers, new KeyedAsyncLock(),
            Substitute.For<IAppLogger<SubscriptionService>>());
    }

    private static CustomerSubscription Subscription(int id, string plan, string state = "active", string? reference = null) =>
        new() { Id = id, PlanHandle = plan, State = state, Reference = reference };

    private void CreatesSubscriptions() =>
        _billing.CreateSubscriptionAsync(CustomerId, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await Task.Delay(20);
                var created = Subscription(_subscriptions.Count + 1, call.ArgAt<string>(1), reference: call.ArgAt<string>(2));
                _subscriptions.Add(created);
                return created;
            });

    private Task AssertCreatedTimes(int times) => _billing.Received(times).CreateSubscriptionAsync(
        Arg.Any<int>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForNewShopper()
    {
        _billing.FindCustomerAsync(UserName, Arg.Any<CancellationToken>()).Returns((BillingCustomer?)null);
        _billing.CreateCustomerAsync(_subscriber, Arg.Any<CancellationToken>()).Returns(new BillingCustomer(CustomerId));
        CreatesSubscriptions();

        var result = await _service.SubscribeAsync(UserName, "pro");

        Assert.True(result.Created);
        Assert.Equal("eshop:42:pro:1", result.Subscription.Reference);
        await _billing.Received(1).CreateCustomerAsync(_subscriber, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ConcurrentRequestsCreateOneSubscription()
    {
        CreatesSubscriptions();

        var results = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => Task.Run(() => _service.SubscribeAsync(UserName, "pro"))));

        Assert.Single(results, r => r.Created);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
        await AssertCreatedTimes(1);
    }

    [Theory]
    [InlineData("active")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("some_future_state")]
    public async Task ReturnsExistingSubscriptionThatHasNotEnded(string state)
    {
        _subscriptions.Add(Subscription(7, "pro", state));

        var result = await _service.SubscribeAsync(UserName, "pro");

        Assert.False(result.Created);
        Assert.Equal(7, result.Subscription.Id);
        await AssertCreatedTimes(0);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    [InlineData("failed_to_create")]
    [InlineData("trial_ended")]
    public async Task SubscribesAgainAfterSubscriptionEnded(string state)
    {
        // A gap in the sequence (e.g. a purged record) must not lead to reusing a reference.
        _subscriptions.Add(Subscription(7, "pro", state, "eshop:42:pro:2"));
        CreatesSubscriptions();

        var result = await _service.SubscribeAsync(UserName, "pro");

        Assert.True(result.Created);
        Assert.Equal("eshop:42:pro:3", result.Subscription.Reference);
    }

    [Fact]
    public async Task AllowsADifferentPlan()
    {
        _subscriptions.Add(Subscription(7, "basic"));
        CreatesSubscriptions();

        var result = await _service.SubscribeAsync(UserName, "pro");

        Assert.True(result.Created);
    }

    [Theory]
    [InlineData(typeof(BillingRejectedException))]  // another process took the reference first
    [InlineData(typeof(BillingUnavailableException))] // written, but the answer was lost
    public async Task AdoptsTheSubscriptionFoundAfterAFailedCreate(Type failure)
    {
        _billing.CreateSubscriptionAsync(CustomerId, "pro", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<CustomerSubscription>>(_ =>
            {
                _subscriptions.Add(Subscription(9, "pro"));
                throw (Exception)Activator.CreateInstance(failure, failure == typeof(BillingRejectedException)
                    ? new object[] { "failed" }
                    : new object?[] { "failed", null })!;
            });

        var result = await _service.SubscribeAsync(UserName, "pro");

        Assert.False(result.Created);
        Assert.Equal(9, result.Subscription.Id);
    }

    [Fact]
    public async Task ReportsTheFailureWhenNothingWasCreated()
    {
        _billing.CreateSubscriptionAsync(CustomerId, "pro", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<CustomerSubscription>>(_ => throw new BillingRejectedException("Declined."));

        var exception = await Assert.ThrowsAsync<BillingRejectedException>(() => _service.SubscribeAsync(UserName, "pro"));

        Assert.Equal("Declined.", exception.Message);
    }

    [Fact]
    public async Task AdoptsTheCustomerCreatedByAnotherProcess()
    {
        _billing.FindCustomerAsync(UserName, Arg.Any<CancellationToken>())
            .Returns((BillingCustomer?)null, new BillingCustomer(CustomerId));
        _billing.CreateCustomerAsync(_subscriber, Arg.Any<CancellationToken>())
            .Returns<Task<BillingCustomer>>(_ => throw new BillingRejectedException("Reference: must be unique."));
        CreatesSubscriptions();

        var result = await _service.SubscribeAsync(UserName, "pro");

        Assert.True(result.Created);
    }

    [Theory]
    [InlineData("unknown", typeof(PlanNotFoundException))]
    [InlineData("card-only", typeof(BillingRejectedException))]
    public async Task RefusesPlanBeforeWritingAnything(string plan, Type expected)
    {
        await Assert.ThrowsAsync(expected, () => _service.SubscribeAsync(UserName, plan));

        await _billing.DidNotReceive().CreateCustomerAsync(Arg.Any<Subscriber>(), Arg.Any<CancellationToken>());
        await AssertCreatedTimes(0);
    }

    [Fact]
    public async Task ListingDoesNotCreateACustomer()
    {
        _billing.FindCustomerAsync(UserName, Arg.Any<CancellationToken>()).Returns((BillingCustomer?)null);

        Assert.Empty(await _service.ListSubscriptionsAsync(UserName));

        await _billing.DidNotReceive().CreateCustomerAsync(Arg.Any<Subscriber>(), Arg.Any<CancellationToken>());
    }
}
