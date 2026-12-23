using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private const string UserName = "jane@example.com";

    private readonly FakeBillingGateway _gateway = new();
    private readonly IUserEmailLookup _emailLookup = Substitute.For<IUserEmailLookup>();
    private readonly SubscriptionService _service;

    public Subscribe()
    {
        _service = new SubscriptionService(_gateway, _emailLookup, Substitute.For<IAppLogger<SubscriptionService>>());
    }

    [Fact]
    public async Task CreatesCustomerAndSubscription()
    {
        _emailLookup.GetEmailAsync(UserName).Returns("jane.new@example.com");

        var result = await _service.SubscribeAsync(UserName, "pro");

        Assert.True(result.Created);
        Assert.Equal("pro", result.Subscription.PlanHandle);
        Assert.Equal("active", result.Subscription.State);
        var customer = Assert.Single(_gateway.CreatedCustomers);
        Assert.Equal("jane.new@example.com", customer.Email);
        Assert.Equal("jane.new", customer.FirstName);
    }

    [Fact]
    public async Task UsesUserNameAsEmailWhenAccountHasNone()
    {
        await _service.SubscribeAsync(UserName, "pro");

        Assert.Equal(UserName, Assert.Single(_gateway.CreatedCustomers).Email);
    }

    [Theory]
    [InlineData(UserName, "pro")]
    [InlineData("JANE@Example.com", "PRO")]
    public async Task ReturnsCurrentSubscriptionWhenRepeated(string userName, string planHandle)
    {
        var first = await _service.SubscribeAsync(UserName, "pro");

        var second = await _service.SubscribeAsync(userName, planHandle);

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Single(_gateway.CreatedCustomers);
        Assert.Single(_gateway.Subscriptions);
    }

    [Fact]
    public async Task CreatesOneCustomerAndSubscriptionForConcurrentRequests()
    {
        _gateway.CreateDuration = TimeSpan.FromMilliseconds(300);

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => _service.SubscribeAsync(UserName, "pro")));

        Assert.Single(results, r => r.Created);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
        // Nobody is told about a subscription that is still being created and could fail
        Assert.All(results, r => Assert.Equal("active", r.Subscription.State));
        Assert.Single(_gateway.CreatedCustomers);
        Assert.Single(_gateway.Subscriptions);
    }

    [Theory]
    [InlineData("canceled", true)]
    [InlineData("expired", true)]
    [InlineData("past_due", false)]
    [InlineData("on_hold", false)]
    [InlineData("some_future_state", false)]
    public async Task CreatesNewSubscriptionOnlyWhenPreviousOneHasEnded(string state, bool expectCreated)
    {
        var first = await _service.SubscribeAsync(UserName, "pro");
        _gateway.SetState(first.Subscription.Reference!, state);

        var second = await _service.SubscribeAsync(UserName, "pro");

        Assert.Equal(expectCreated, second.Created);
        Assert.Equal(expectCreated, first.Subscription.Id != second.Subscription.Id);
    }

    [Fact]
    public async Task KeepsPlansAndUsersApart()
    {
        await _service.SubscribeAsync(UserName, "pro");

        Assert.True((await _service.SubscribeAsync(UserName, "basic")).Created);
        Assert.Single(_gateway.CreatedCustomers);

        await _service.ListSubscriptionsAsync("john@example.com");
        Assert.Single(_gateway.CreatedCustomers); // Reading never creates a customer
        Assert.Empty(await _service.ListSubscriptionsAsync("john@example.com"));
    }

    [Fact]
    public async Task RejectsUnknownPlanWithoutCreatingCustomer()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => _service.SubscribeAsync(UserName, "nope"));

        Assert.Empty(_gateway.CreatedCustomers);
    }

    [Fact]
    public async Task RejectsPlanThatRequiresPaymentMethodWithoutCreatingCustomer()
    {
        await Assert.ThrowsAsync<BillingRequestRejectedException>(() => _service.SubscribeAsync(UserName, "card"));

        Assert.Empty(_gateway.CreatedCustomers);
    }

    [Fact]
    public async Task PassesOnRejectionThatIsNotAConflict()
    {
        _gateway.RejectSubscriptionsWith = new BillingRequestRejectedException("Product: is not available.");

        var ex = await Assert.ThrowsAsync<BillingRequestRejectedException>(() => _service.SubscribeAsync(UserName, "pro"));

        Assert.Equal("Product: is not available.", ex.Message);
    }
}
