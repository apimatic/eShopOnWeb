using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private readonly Subscriber _subscriber = new("shopper@example.com");

    private static SubscriptionService CreateService(IBillingProvider provider) =>
        new(provider, Substitute.For<IAppLogger<SubscriptionService>>(), TimeSpan.FromMilliseconds(10));

    [Fact]
    public async Task CreatesCustomerAndSubscription()
    {
        var provider = new FakeBillingProvider();

        var result = await CreateService(provider).SubscribeAsync(_subscriber, "pro");

        Assert.True(result.Created);
        Assert.Equal("active", result.Subscription.State);
        Assert.Equal("pro", result.Subscription.PlanHandle);
        Assert.Equal(_subscriber.Reference, Assert.Single(provider.Customers).Reference);
        Assert.Single(provider.Subscriptions);
    }

    [Fact]
    public async Task CreatesOnlyOneCustomerAndSubscriptionGivenSimultaneousRequests()
    {
        var provider = new FakeBillingProvider(signupDuration: TimeSpan.FromMilliseconds(40));

        // One service per request, as in separate requests or even separate hosts.
        var results = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(_ => CreateService(provider).SubscribeAsync(_subscriber, "pro")));

        Assert.Single(provider.Customers);
        var subscription = Assert.Single(provider.Subscriptions);
        Assert.Single(results, r => r.Created);
        Assert.All(results, r => Assert.Equal((subscription.Id, "active"), (r.Subscription.Id, r.Subscription.State)));
    }

    [Theory]
    [InlineData("active")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    public async Task ReturnsExistingSubscriptionGivenOngoingState(string state)
    {
        var provider = new FakeBillingProvider();
        var service = CreateService(provider);
        var first = await service.SubscribeAsync(_subscriber, "pro");
        provider.SetState(first.Subscription.Id, state);

        var second = await service.SubscribeAsync(new Subscriber("SHOPPER@example.com"), "pro");

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Equal(state, second.Subscription.State);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    public async Task CreatesNewSubscriptionGivenPreviousOneEnded(string state)
    {
        var provider = new FakeBillingProvider();
        var service = CreateService(provider);
        var first = await service.SubscribeAsync(_subscriber, "pro");
        provider.SetState(first.Subscription.Id, state);

        var second = await service.SubscribeAsync(_subscriber, "pro");

        Assert.True(second.Created);
        Assert.NotEqual(first.Subscription.Id, second.Subscription.Id);
        Assert.Equal(2, provider.Subscriptions.Count);
        Assert.Single(provider.Customers);
    }

    [Fact]
    public async Task ReturnsExistingSubscriptionGivenItWasCreatedOutsideThisApplication()
    {
        var provider = new FakeBillingProvider();
        provider.Subscriptions.Add(new BillingSubscription(77, "active") { PlanHandle = "pro" });

        var result = await CreateService(provider).SubscribeAsync(_subscriber, "pro");

        Assert.False(result.Created);
        Assert.Equal(77, result.Subscription.Id);
    }

    [Fact]
    public async Task KeepsShoppersAndPlansApart()
    {
        var provider = new FakeBillingProvider();
        var service = CreateService(provider);

        Assert.True((await service.SubscribeAsync(_subscriber, "pro")).Created);
        Assert.True((await service.SubscribeAsync(_subscriber, "basic")).Created);
        Assert.True((await service.SubscribeAsync(new Subscriber("other@example.com"), "pro")).Created);

        Assert.Equal(2, provider.Customers.Count);
        Assert.Equal(2, (await service.ListSubscriptionsAsync(_subscriber)).Count);
    }

    [Fact]
    public async Task ThrowsWithoutCreatingAnythingGivenUnknownPlan()
    {
        var provider = new FakeBillingProvider();

        await Assert.ThrowsAsync<PlanNotFoundException>(() => CreateService(provider).SubscribeAsync(_subscriber, "nope"));

        Assert.Empty(provider.Customers);
    }

    [Fact]
    public async Task ThrowsGivenPlanThatRequiresPaymentMethod()
    {
        var provider = new FakeBillingProvider();

        await Assert.ThrowsAsync<PaymentMethodRequiredException>(() => CreateService(provider).SubscribeAsync(_subscriber, "card-only"));

        Assert.Empty(provider.Subscriptions);
    }

    [Fact]
    public async Task ListsNothingAndCreatesNoCustomerGivenNewShopper()
    {
        var provider = new FakeBillingProvider();

        Assert.Empty(await CreateService(provider).ListSubscriptionsAsync(_subscriber));
        Assert.Empty(provider.Customers);
    }
}
