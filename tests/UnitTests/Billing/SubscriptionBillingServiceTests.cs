using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Billing;

public class SubscriptionBillingServiceTests
{
    private const string TestUser = "jane.doe@example.com";
    private const string TestFamily = "test-family";
    private const string TestPlan = "pro-plan";

    private readonly FakeMaxioClient _client = new();
    private readonly SubscriptionBillingService _service;

    public SubscriptionBillingServiceTests()
    {
        var options = Options.Create(new MaxioOptions
        {
            ApiKey = "test-key",
            Subdomain = "test-site",
            ProductFamilyHandle = TestFamily
        });

        _service = new SubscriptionBillingService(
            _client,
            options,
            Substitute.For<IAppLogger<SubscriptionBillingService>>());
    }

    private MaxioProduct SeedPlan(string handle = TestPlan, int priceInCents = 29900, bool archived = false, string? familyHandle = TestFamily)
        => _client.AddProduct(handle, familyHandle, priceInCents, archived);

    [Fact]
    public async Task SubscribeAsync_CreatesCustomerAndSubscriptionWithDeterministicReferences()
    {
        SeedPlan();

        var result = await _service.SubscribeAsync(TestUser, TestUser, TestPlan);

        Assert.True(result.WasCreated);

        var customerReference = "eshoponweb:jane.doe@example.com";
        var subscriptionReference = "eshoponweb:jane.doe@example.com:pro-plan";

        Assert.Equal(1, _client.CreateCustomerCallCount);
        Assert.Equal(1, _client.CreateSubscriptionCallCount);
        Assert.True(_client.CustomersByReference.ContainsKey(customerReference));
        Assert.True(_client.SubscriptionsByReference.ContainsKey(subscriptionReference));

        var customer = _client.CustomersByReference[customerReference];
        Assert.Equal("Jane", customer.FirstName);
        Assert.Equal("Doe", customer.LastName);
        Assert.Equal(TestUser, customer.Email);

        Assert.Equal(subscriptionReference, result.Subscription.Reference);
        Assert.Equal(TestPlan, result.Subscription.Product?.Handle);
    }

    [Fact]
    public async Task SubscribeAsync_SingleTokenEmail_UsesSameNameForFirstAndLast()
    {
        SeedPlan();
        var user = "support@example.com";

        await _service.SubscribeAsync(user, user, TestPlan);

        var customer = _client.CustomersByReference[$"eshoponweb:{user}"];
        Assert.Equal("Support", customer.FirstName);
        Assert.Equal("Support", customer.LastName);
    }

    [Fact]
    public async Task SubscribeAsync_IsIdempotent_WhenCustomerAndSubscriptionAlreadyExist()
    {
        SeedPlan();
        var customer = _client.AddCustomer("eshoponweb:jane.doe@example.com", TestUser);
        _client.AddSubscription("eshoponweb:jane.doe@example.com:pro-plan", customer, _client.Products[0]);

        var result = await _service.SubscribeAsync(TestUser, TestUser, TestPlan);

        Assert.False(result.WasCreated);
        Assert.Equal(0, _client.CreateCustomerCallCount);
        Assert.Equal(0, _client.CreateSubscriptionCallCount);
        Assert.Single(_client.CustomersByReference);
        Assert.Single(_client.SubscriptionsByReference);
    }

    [Fact]
    public async Task SubscribeAsync_DoesNotCreateSecondSubscriptionForDifferentPlan()
    {
        SeedPlan("pro-plan");
        _client.AddProduct("basic-plan", TestFamily, 2900);

        var first = await _service.SubscribeAsync(TestUser, TestUser, "pro-plan");
        var second = await _service.SubscribeAsync(TestUser, TestUser, "basic-plan");

        Assert.True(first.WasCreated);
        Assert.True(second.WasCreated);
        Assert.Equal(1, _client.CreateCustomerCallCount); // one customer total
        Assert.Equal(2, _client.SubscriptionsByReference.Count); // one subscription per plan
    }

    [Fact]
    public async Task SubscribeAsync_AttachesConfiguredSignupCardWhenSet()
    {
        SeedPlan();
        var options = Options.Create(new MaxioOptions
        {
            ApiKey = "test-key",
            Subdomain = "test-site",
            ProductFamilyHandle = TestFamily,
            SignupCardNumber = "4111111111111111"
        });
        var service = new SubscriptionBillingService(_client, options, Substitute.For<IAppLogger<SubscriptionBillingService>>());

        await service.SubscribeAsync(TestUser, TestUser, TestPlan);

        Assert.NotNull(_client.LastSignupCardAttributes);
        Assert.Equal("4111111111111111", _client.LastSignupCardAttributes.FullNumber);
        Assert.Equal(12, _client.LastSignupCardAttributes.ExpirationMonth);
        Assert.True(_client.LastSignupCardAttributes.ExpirationYear > DateTime.UtcNow.Year);
    }

    [Fact]
    public async Task SubscribeAsync_DoesNotAttachCardWhenNotConfigured()
    {
        SeedPlan();

        await _service.SubscribeAsync(TestUser, TestUser, TestPlan);

        Assert.Null(_client.LastSignupCardAttributes);
    }

    [Fact]
    public async Task SubscribeAsync_RecoversWhenCustomerCreationLosesRace()
    {
        SeedPlan();
        _client.FailNextCustomerCreateWithConflict = true;

        var result = await _service.SubscribeAsync(TestUser, TestUser, TestPlan);

        Assert.True(result.WasCreated);
        Assert.Single(_client.CustomersByReference); // no duplicate customer
        Assert.Equal(1, _client.CreateSubscriptionCallCount);
    }

    [Fact]
    public async Task SubscribeAsync_RecoversWhenSubscriptionCreationLosesRace()
    {
        SeedPlan();
        _client.FailNextSubscriptionCreateWithConflict = true;

        var result = await _service.SubscribeAsync(TestUser, TestUser, TestPlan);

        Assert.False(result.WasCreated); // the racing subscription was returned instead
        Assert.Single(_client.SubscriptionsByReference);
    }

    [Fact]
    public async Task SubscribeAsync_ThrowsNotFoundForUnknownPlan()
    {
        var ex = await Assert.ThrowsAsync<SubscriptionBillingException>(
            () => _service.SubscribeAsync(TestUser, TestUser, "does-not-exist"));

        Assert.Equal(404, ex.StatusCode);
        Assert.Equal(0, _client.CreateCustomerCallCount); // no customer created for an invalid plan
    }

    [Fact]
    public async Task SubscribeAsync_ThrowsBadRequestForPlanOutsideConfiguredFamily()
    {
        SeedPlan(familyHandle: "other-family");

        var ex = await Assert.ThrowsAsync<SubscriptionBillingException>(
            () => _service.SubscribeAsync(TestUser, TestUser, TestPlan));

        Assert.Equal(400, ex.StatusCode);
    }

    [Fact]
    public async Task SubscribeAsync_ThrowsBadRequestForArchivedPlan()
    {
        SeedPlan(archived: true);

        var ex = await Assert.ThrowsAsync<SubscriptionBillingException>(
            () => _service.SubscribeAsync(TestUser, TestUser, TestPlan));

        Assert.Equal(400, ex.StatusCode);
    }

    [Fact]
    public async Task SubscribeAsync_ThrowsForMissingPlanHandle()
    {
        await Assert.ThrowsAsync<ArgumentException>(
            () => _service.SubscribeAsync(TestUser, TestUser, "  "));
    }

    [Fact]
    public async Task SubscribeAsync_ThrowsBadRequestWhenNoEmailCanBeDetermined()
    {
        SeedPlan();

        var ex = await Assert.ThrowsAsync<SubscriptionBillingException>(
            () => _service.SubscribeAsync("plaintext-username", null, TestPlan));

        Assert.Equal(400, ex.StatusCode);
        Assert.Equal(0, _client.CreateCustomerCallCount);
    }

    [Fact]
    public async Task SubscribeAsync_FallsBackToUserNameAsEmail()
    {
        SeedPlan();

        await _service.SubscribeAsync(TestUser, null, TestPlan);

        var customer = _client.CustomersByReference["eshoponweb:jane.doe@example.com"];
        Assert.Equal(TestUser, customer.Email);
    }

    [Fact]
    public async Task GetPlansAsync_ExcludesArchivedPlansAndSortsByPrice()
    {
        _client.AddProduct("middle", TestFamily, 2900);
        _client.AddProduct("cheap", TestFamily, 500);
        _client.AddProduct("pricey", TestFamily, 29900);
        _client.AddProduct("gone", TestFamily, 100, archived: true);

        var plans = await _service.GetPlansAsync();

        Assert.Equal(new[] { "cheap", "middle", "pricey" }, plans.Select(p => p.Handle).ToArray());
    }

    [Fact]
    public async Task GetSubscriptionsAsync_ReturnsEmptyWhenUserHasNoCustomer()
    {
        var subscriptions = await _service.GetSubscriptionsAsync(TestUser);

        Assert.Empty(subscriptions);
    }

    [Fact]
    public async Task GetSubscriptionsAsync_ReturnsOnlyTheUsersSubscriptionsNewestFirst()
    {
        SeedPlan();
        var mine = _client.AddCustomer("eshoponweb:jane.doe@example.com", TestUser);
        var someoneElse = _client.AddCustomer("eshoponweb:other@example.com", "other@example.com");

        var older = _client.AddSubscription("eshoponweb:jane.doe@example.com:pro-plan", mine, _client.Products[0]);
        older.CreatedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        var newer = _client.AddSubscription("old-ref", mine, _client.Products[0]);
        newer.CreatedAt = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

        _client.AddSubscription("other-user-sub", someoneElse, _client.Products[0]);

        var subscriptions = await _service.GetSubscriptionsAsync(TestUser);

        Assert.Equal(new[] { "old-ref", "eshoponweb:jane.doe@example.com:pro-plan" },
            subscriptions.Select(s => s.Reference).ToArray());
    }

    [Fact]
    public async Task GetSubscriptionsAsync_ThrowsForMissingUserName()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _service.GetSubscriptionsAsync(" "));
    }
}