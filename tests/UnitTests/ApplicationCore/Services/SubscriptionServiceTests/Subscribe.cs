using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private const string User = "shopper@example.com";

    private readonly FakeBillingGateway _billing = new();
    private readonly IShopperDirectory _shoppers = Substitute.For<IShopperDirectory>();
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _shoppers.FindAsync(Arg.Any<string>()).Returns(call => new Shopper(call.Arg<string>(), call.Arg<string>()));
        _service = new SubscriptionService(_billing, _shoppers, Substitute.For<IAppLogger<SubscriptionService>>());
    }

    [Fact]
    public async Task CreatesCustomerAndSubscriptionForNewShopper()
    {
        var result = await _service.SubscribeAsync(User, "pro");

        Assert.True(result.Created);
        Assert.Equal("pro", result.Subscription.PlanHandle);
        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task ReturnsExistingSubscriptionWhenRepeated()
    {
        var first = await _service.SubscribeAsync(User, "pro");
        var second = await _service.SubscribeAsync(User.ToUpperInvariant(), "PRO");

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task CreatesOnlyOneSubscriptionWhenConcurrent()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => _service.SubscribeAsync(User, "pro"))));

        Assert.Single(results, r => r.Created);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task AllowsSubscribingToAnotherPlan()
    {
        await _service.SubscribeAsync(User, "pro");
        var result = await _service.SubscribeAsync(User, "basic");

        Assert.True(result.Created);
        Assert.Equal(2, _billing.Subscriptions.Count);
    }

    [Fact]
    public async Task CreatesNewSubscriptionAfterEarlierOnesEnded()
    {
        await _service.SubscribeAsync(User, "pro");
        _billing.CancelAll();
        await _service.SubscribeAsync(User, "pro");
        _billing.CancelAll();

        var result = await _service.SubscribeAsync(User, "pro");

        Assert.True(result.Created);
        Assert.Equal(3, _billing.Subscriptions.Count);
        Assert.Single(_billing.Subscriptions.Values, s => s.IsCurrent);
    }

    [Fact]
    public async Task SkipsReferenceTakenByASubscriptionThatEndedMeanwhile()
    {
        var taken = BillingReferences.ForSubscription(BillingReferences.ForCustomer(User), "pro", 1);
        _billing.BeforeCreateSubscription = () =>
        {
            _billing.BeforeCreateSubscription = null;
            _billing.Add(taken, "pro", "canceled");
        };

        var result = await _service.SubscribeAsync(User, "pro");

        Assert.True(result.Created);
        Assert.NotEqual(taken, result.Subscription.Reference);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WaitsForSubscriptionAnotherRequestIsStillCreating(bool isListedAlready)
    {
        var reference = BillingReferences.ForSubscription(BillingReferences.ForCustomer(User), "pro", 1);
        _billing.Customers[BillingReferences.ForCustomer(User)] = 1;
        var finished = Task.CompletedTask;
        void StartOtherRequest()
        {
            _billing.BeforeCreateSubscription = null;
            _billing.Add(reference, "pro", "pending");
            finished = _billing.FinishPendingAsync(reference, succeeds: true);
        }
        if (isListedAlready)
        {
            StartOtherRequest();
        }
        else
        {
            _billing.BeforeCreateSubscription = StartOtherRequest;
        }

        var result = await _service.SubscribeAsync(User, "pro");
        await finished;

        Assert.False(result.Created);
        Assert.Equal("active", result.Subscription.State);
        Assert.NotNull(result.Subscription.NextBillingAt);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task CreatesSubscriptionWhenTheOtherRequestFailsAfterAll()
    {
        var reference = BillingReferences.ForSubscription(BillingReferences.ForCustomer(User), "pro", 1);
        _billing.BeforeCreateSubscription = () =>
        {
            _billing.BeforeCreateSubscription = null;
            _billing.Add(reference, "pro", "pending");
            _ = _billing.FinishPendingAsync(reference, succeeds: false);
        };

        var result = await _service.SubscribeAsync(User, "pro");

        Assert.True(result.Created);
        Assert.Equal("active", result.Subscription.State);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task RecoversSubscriptionWhenTheResponseWasLost()
    {
        _billing.AfterCreateSubscription = new BillingUnavailableException("timeout");

        var result = await _service.SubscribeAsync(User, "pro");

        Assert.True(result.Created);
        Assert.Equal(_billing.Subscriptions.Values.Single().Id, result.Subscription.Id);
    }

    [Fact]
    public async Task FailsWithoutDuplicatingWhenProviderIsDown()
    {
        _billing.BeforeCreateSubscription = () => throw new BillingUnavailableException("down");
        await Assert.ThrowsAsync<BillingUnavailableException>(() => _service.SubscribeAsync(User, "pro"));
        Assert.Empty(_billing.Subscriptions);

        _billing.BeforeCreateSubscription = null;
        await _service.SubscribeAsync(User, "pro");
        Assert.Single(_billing.Customers);
        Assert.Single(_billing.Subscriptions);
    }

    [Fact]
    public async Task RejectsUnknownPlanWithoutCreatingCustomer()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _service.SubscribeAsync(User, "nope"));

        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task RejectsPlanRequiringPaymentMethodWithoutCreatingCustomer()
    {
        _billing.Plans.Add(FakeBillingGateway.Plan("card-only", 5m, requiresPaymentMethod: true));

        await Assert.ThrowsAsync<BillingRejectedException>(() => _service.SubscribeAsync(User, "card-only"));

        Assert.Empty(_billing.Customers);
    }

    [Fact]
    public async Task RejectsUnknownUser()
    {
        _shoppers.FindAsync(User).Returns((Shopper?)null);

        await Assert.ThrowsAsync<ShopperNotFoundException>(() => _service.SubscribeAsync(User, "pro"));
    }

    [Fact]
    public async Task ListsNothingForShopperUnknownToBilling()
    {
        Assert.Empty(await _service.ListSubscriptionsAsync(User));
        Assert.Empty(_billing.Customers);
    }
}
