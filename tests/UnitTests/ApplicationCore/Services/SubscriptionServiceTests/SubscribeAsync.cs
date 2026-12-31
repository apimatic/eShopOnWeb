using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class SubscribeAsync
{
    private const long CustomerId = 42;
    private const string Plan = "pro";

    private readonly Subscriber _subscriber = Subscriber.FromAccount("Jane.Doe@example.com", "Jane.Doe@example.com");
    private readonly ISubscriptionBillingGateway _billing = Substitute.For<ISubscriptionBillingGateway>();
    private readonly List<CustomerSubscription> _subscriptions = new();

    public SubscribeAsync()
    {
        _billing.ListPlansAsync(Arg.Any<CancellationToken>())
            .Returns(new[] { new SubscriptionPlan(Plan, "Pro", null, 29900, 1, "month", false) });
        _billing.FindCustomerIdAsync(_subscriber.CustomerReference, Arg.Any<CancellationToken>()).Returns(CustomerId);
        _billing.ListSubscriptionsAsync(CustomerId, Arg.Any<CancellationToken>())
            .Returns(_ => _subscriptions.ToList());
        _billing.CreateSubscriptionAsync(CustomerId, Plan, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Record(call.ArgAt<string>(2)));
    }

    private SubscriptionService Service() =>
        new(_billing, new KeyedLock(), Substitute.For<IAppLogger<SubscriptionService>>());

    private CustomerSubscription Record(string reference, string state = "active")
    {
        var subscription = new CustomerSubscription(_subscriptions.Count + 1, reference, state, Plan, "Pro", 29900, "USD",
            1, "month", DateTimeOffset.UtcNow.AddMonths(1), null, DateTimeOffset.UtcNow, false, "remittance");
        _subscriptions.Add(subscription);
        return subscription;
    }

    [Fact]
    public async Task CreatesCustomerThenSubscriptionForNewUser()
    {
        _billing.FindCustomerIdAsync(_subscriber.CustomerReference, Arg.Any<CancellationToken>()).Returns((long?)null);
        _billing.CreateCustomerAsync(_subscriber, Arg.Any<CancellationToken>()).Returns(CustomerId);

        var result = await Service().SubscribeAsync(_subscriber, Plan);

        Assert.True(result.Created);
        Assert.Equal("jane.doe@example.com:pro:1", result.Subscription.Reference);
        await _billing.Received(1).CreateCustomerAsync(_subscriber, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReturnsExistingSubscriptionWithoutCreatingAnother()
    {
        Record("jane.doe@example.com:pro:1");

        var result = await Service().SubscribeAsync(_subscriber, "PRO");

        Assert.False(result.Created);
        await _billing.DidNotReceive().CreateCustomerAsync(Arg.Any<Subscriber>(), Arg.Any<CancellationToken>());
        await _billing.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!, default);
    }

    [Fact]
    public async Task ConcurrentRequestsCreateOnlyOneSubscription()
    {
        var service = Service();

        var results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => service.SubscribeAsync(_subscriber, Plan))));

        Assert.Single(_subscriptions);
        Assert.Single(results, r => r.Created);
    }

    [Fact]
    public async Task UsesNewReferenceWhenResubscribingAfterCancellation()
    {
        Record("jane.doe@example.com:pro:1", state: "canceled");

        var result = await Service().SubscribeAsync(_subscriber, Plan);

        Assert.True(result.Created);
        Assert.Equal("jane.doe@example.com:pro:2", result.Subscription.Reference);
    }

    [Fact]
    public async Task RecoversWhenResponseIsLostAfterSignupSucceeded()
    {
        _billing.CreateSubscriptionAsync(CustomerId, Plan, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<CustomerSubscription>(call =>
            {
                Record(call.ArgAt<string>(2));
                throw new BillingUnavailableException("timeout");
            });

        var result = await Service().SubscribeAsync(_subscriber, Plan);

        Assert.True(result.Created);
        Assert.Single(_subscriptions);
    }

    [Fact]
    public async Task ReturnsWinnersSubscriptionWhenAnotherInstanceGotThereFirst()
    {
        _billing.CreateSubscriptionAsync(CustomerId, Plan, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<CustomerSubscription>(call =>
            {
                Record(call.ArgAt<string>(2));
                throw new BillingReferenceTakenException(call.ArgAt<string>(2));
            });

        var result = await Service().SubscribeAsync(_subscriber, Plan);

        Assert.False(result.Created);
        Assert.Single(_subscriptions);
    }

    [Fact]
    public async Task WaitsForAPendingSignupToSettle()
    {
        var pending = Record("jane.doe@example.com:pro:1", state: "pending");
        _billing.ListSubscriptionsAsync(CustomerId, Arg.Any<CancellationToken>())
            .Returns(new[] { pending }, new[] { pending with { State = "active" } });

        var result = await Service().SubscribeAsync(_subscriber, Plan);

        Assert.False(result.Created);
        Assert.Equal("active", result.Subscription.State);
    }

    [Fact]
    public async Task SurfacesFailureWhenNothingWasCreated()
    {
        _billing.CreateSubscriptionAsync(CustomerId, Plan, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new BillingUnavailableException("down"));

        await Assert.ThrowsAsync<BillingUnavailableException>(() => Service().SubscribeAsync(_subscriber, Plan));
    }

    [Fact]
    public async Task RejectsUnknownPlanBeforeWritingAnything()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => Service().SubscribeAsync(_subscriber, "nope"));

        await _billing.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default);
        await _billing.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!, default);
    }
}
