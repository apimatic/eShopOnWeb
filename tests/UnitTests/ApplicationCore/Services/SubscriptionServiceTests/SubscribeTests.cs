using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class SubscribeTests
{
    private const string UserName = "Shopper@Example.com";
    private const string CustomerReference = "eshop:shopper@example.com";

    private readonly FakeBillingGateway _billing = new();
    private readonly ISubscriberDirectory _directory = Substitute.For<ISubscriberDirectory>();
    private readonly KeyedAsyncLock _locks = new();

    public SubscribeTests()
    {
        _directory.FindAsync(UserName).Returns(new Subscriber(UserName, UserName));
    }

    // A new lock per service stands in for a second application instance.
    private SubscriptionService CreateService(KeyedAsyncLock? locks = null) =>
        new(_billing, _directory, locks ?? _locks, Substitute.For<IAppLogger<SubscriptionService>>())
        {
            ReferenceLookupDelay = TimeSpan.Zero
        };

    private Task<SubscribeResult> Subscribe(string plan = "pro", SubscriptionService? service = null) =>
        (service ?? CreateService()).SubscribeAsync(UserName, plan, CancellationToken.None);

    [Fact]
    public async Task CreatesCustomerAndSubscriptionWithDeterministicReferences()
    {
        var result = await Subscribe();

        Assert.True(result.Created);
        Assert.Equal(CustomerReference, Assert.Single(_billing.Customers).Key);
        Assert.Equal($"{CustomerReference}:pro:1", result.Subscription.Reference);
    }

    [Fact]
    public async Task RepeatingReturnsTheExistingSubscription()
    {
        var first = await Subscribe();
        var second = await Subscribe();

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Subscribe()));

        Assert.Single(results, r => r.Created);
        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
        Assert.Equal(1, _billing.SubscriptionCreateCalls);
    }

    [Fact]
    public async Task ConcurrentInstancesAreStoppedByTheUniqueReference()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(_ => Subscribe(service: CreateService(new KeyedAsyncLock()))));

        Assert.Single(_billing.Customers);
        var subscription = Assert.Single(_billing.Subscriptions);
        Assert.All(results, r => Assert.Equal(subscription.Id, r.Subscription.Id));
    }

    [Fact]
    public async Task WaitsForASubscriptionStillBeingSetUpElsewhere()
    {
        _billing.Customers[CustomerReference] = 7;
        _billing.Add(7, "pro", "active", $"{CustomerReference}:pro:1");
        _billing.StaleSubscriptionLists = 1;
        _billing.PendingReads = 2;

        var result = await Subscribe();

        Assert.False(result.Created);
        Assert.Equal("active", result.Subscription.State);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    [InlineData("trial_ended")]
    public async Task CanSubscribeAgainAfterASubscriptionEnds(string endedState)
    {
        _billing.Customers[CustomerReference] = 7;
        _billing.Add(7, "pro", endedState, $"{CustomerReference}:pro:1");

        var result = await Subscribe();

        Assert.True(result.Created);
        Assert.Equal($"{CustomerReference}:pro:2", result.Subscription.Reference);
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("a_state_added_later")]
    public async Task DoesNotEnrolTwiceWhileASubscriptionHasNotEnded(string state)
    {
        _billing.Customers[CustomerReference] = 7;
        _billing.Add(7, "pro", state, null);

        var result = await Subscribe();

        Assert.False(result.Created);
        Assert.Equal(0, _billing.SubscriptionCreateCalls);
    }

    [Fact]
    public async Task SkipsAReferenceHeldByAnEndedSubscriptionThatWasNotListed()
    {
        _billing.Customers[CustomerReference] = 7;
        _billing.Add(7, "pro", "canceled", $"{CustomerReference}:pro:1");
        _billing.StaleSubscriptionLists = 1;

        var result = await Subscribe();

        Assert.True(result.Created);
        Assert.Equal($"{CustomerReference}:pro:2", result.Subscription.Reference);
    }

    [Fact]
    public async Task RecoversWhenTheCreateResponseIsLost()
    {
        _billing.LoseNextCreateResponse = true;

        var result = await Subscribe();

        Assert.True(result.Created);
        Assert.Equal(Assert.Single(_billing.Subscriptions).Id, result.Subscription.Id);
    }

    [Fact]
    public async Task SurfacesARejectionAndCanBeRetried()
    {
        _billing.CreateFailure = new BillingRejectedException(new[] { "No payment method was on file" });
        await Assert.ThrowsAsync<BillingRejectedException>(() => Subscribe());

        _billing.CreateFailure = null;
        Assert.True((await Subscribe()).Created);
    }

    [Fact]
    public async Task SurfacesAnOutageWhenNothingWasCreated()
    {
        _billing.CreateFailure = new BillingUnavailableException("down");

        await Assert.ThrowsAsync<BillingUnavailableException>(() => Subscribe());
        Assert.Equal(1, _billing.SubscriptionCreateCalls);
    }

    [Theory]
    [InlineData("nope", typeof(PlanNotFoundException))]
    [InlineData("PRO", typeof(PlanNotFoundException))]
    [InlineData("card", typeof(PaymentMethodRequiredException))]
    public async Task RefusesPlansThatCannotBeSubscribedWithoutWritingAnything(string plan, Type expected)
    {
        await Assert.ThrowsAsync(expected, () => Subscribe(plan));

        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task ListingSubscriptionsNeverCreatesACustomer()
    {
        var subscriptions = await CreateService().ListSubscriptionsAsync(UserName, CancellationToken.None);

        Assert.Empty(subscriptions);
        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task RejectsAUserThatNoLongerExists()
    {
        await Assert.ThrowsAsync<UnknownSubscriberException>(
            () => CreateService().SubscribeAsync("gone@example.com", "pro", CancellationToken.None));
    }
}
