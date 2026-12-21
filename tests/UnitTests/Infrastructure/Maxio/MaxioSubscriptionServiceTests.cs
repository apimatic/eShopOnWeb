using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

public class MaxioSubscriptionServiceTests
{
    private const string Username = "demouser@microsoft.com";

    private static MaxioSubscriptionService CreateService(FakeMaxioBillingApi api, MaxioOptions? options = null)
    {
        options ??= new MaxioOptions
        {
            ApiKey = "test-api-key",
            Subdomain = "test-site",
            ProductFamilyHandle = "test-family"
        };

        return new MaxioSubscriptionService(api, Options.Create(options), new NoOpAppLogger<MaxioSubscriptionService>());
    }

    [Fact]
    public async Task GetPlansAsync_MapsPlansAndExcludesArchived()
    {
        var api = new FakeMaxioBillingApi();
        api.FamilyProducts.Add(FakeMaxioBillingApi.Product("eshop-pro", 1, 29900));
        api.FamilyProducts.Add(FakeMaxioBillingApi.Product("basic-plan", 2, 2900));
        api.FamilyProducts.Add(FakeMaxioBillingApi.Product("old-plan", 3, 1000, archived: true));

        var plans = await CreateService(api).GetPlansAsync();

        Assert.Equal(2, plans.Count);
        Assert.DoesNotContain(plans, plan => plan.Handle == "old-plan");

        var pro = plans.Single(plan => plan.Handle == "eshop-pro");
        Assert.Equal(1, pro.Id);
        Assert.Equal("eshop-pro", pro.Handle);
        Assert.Equal(29900, pro.PriceInCents);
        Assert.Equal(1, pro.Interval);
        Assert.Equal("month", pro.IntervalUnit);
    }

    [Fact]
    public async Task SubscribeAsync_CreatesCustomerAndSubscription_WhenNeitherExists()
    {
        var api = new FakeMaxioBillingApi();
        api.FamilyProducts.Add(FakeMaxioBillingApi.Product("eshop-pro", 1));

        var result = await CreateService(api).SubscribeAsync(Username, "eshop-pro");

        Assert.True(result.WasCreated);
        Assert.Equal("active", result.Subscription.State);
        Assert.Equal("eshop-pro", result.Subscription.ProductHandle);
        Assert.Equal(29900, result.Subscription.PriceInCents);
        Assert.NotNull(result.Subscription.NextBillingDate);

        // Customer created once, keyed by username.
        var customerCall = Assert.Single(api.CreateCustomerCalls);
        Assert.Equal(Username, customerCall.Reference);
        Assert.Equal(Username, customerCall.Email);

        // Subscription created against the resolved customer with remittance collection.
        var (subscriptionCall, token) = Assert.Single(api.CreateSubscriptionCalls);
        Assert.Equal("eshop-pro", subscriptionCall.ProductHandle);
        Assert.Equal(api.CustomersByReference[Username].Id, subscriptionCall.CustomerId);
        Assert.Equal("remittance", subscriptionCall.PaymentCollectionMethod);

        // Deterministic duplicate-prevention token for this (family, user, plan).
        Assert.Equal(
            MaxioSubscriptionService.BuildUniquenessToken("test-family", Username, "eshop-pro"),
            token);
    }

    [Fact]
    public async Task SubscribeAsync_ReturnsExistingSubscription_WhenAlreadyEnrolled()
    {
        var api = new FakeMaxioBillingApi();
        api.FamilyProducts.Add(FakeMaxioBillingApi.Product("eshop-pro", 1));

        var service = CreateService(api);
        var first = await service.SubscribeAsync(Username, "eshop-pro");
        var second = await service.SubscribeAsync(Username, "eshop-pro");

        Assert.True(first.WasCreated);
        Assert.False(second.WasCreated);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);

        // Only one customer and one subscription ever created.
        Assert.Single(api.CreateCustomerCalls);
        Assert.Single(api.CreateSubscriptionCalls);
    }

    [Fact]
    public async Task SubscribeAsync_ReturnsExistingSubscription_ForEveryLiveState()
    {
        foreach (var state in new[] { "active", "trialing", "past_due", "awaiting_signup", "on_hold", "paused" })
        {
            var api = new FakeMaxioBillingApi();
            api.FamilyProducts.Add(FakeMaxioBillingApi.Product("eshop-pro", 1));

            var customer = await SeedCustomerAsync(api);
            api.Subscriptions.Add(new MaxioSubscription
            {
                Id = 7000,
                State = state,
                Customer = new MaxioSubscriptionCustomer { Id = customer.Id, Reference = customer.Reference },
                Product = api.FamilyProducts[0],
                ProductPriceInCents = 29900
            });

            var result = await CreateService(api).SubscribeAsync(Username, "eshop-pro");

            Assert.False(result.WasCreated, $"state '{state}' should block duplicate enrollment");
            Assert.Equal(7000, result.Subscription.Id);
            Assert.Empty(api.CreateSubscriptionCalls);
        }
    }

    [Fact]
    public async Task SubscribeAsync_CreatesNewSubscription_WhenPreviousWasCanceled()
    {
        var api = new FakeMaxioBillingApi();
        api.FamilyProducts.Add(FakeMaxioBillingApi.Product("eshop-pro", 1));

        var customer = await SeedCustomerAsync(api);
        api.Subscriptions.Add(new MaxioSubscription
        {
            Id = 7000,
            State = "canceled",
            Customer = new MaxioSubscriptionCustomer { Id = customer.Id, Reference = customer.Reference },
            Product = api.FamilyProducts[0],
            ProductPriceInCents = 29900
        });

        var result = await CreateService(api).SubscribeAsync(Username, "eshop-pro");

        Assert.True(result.WasCreated);
        Assert.NotEqual(7000, result.Subscription.Id);
        Assert.Equal(2, api.Subscriptions.Count);
    }

    [Fact]
    public async Task SubscribeAsync_UnknownPlanHandle_ThrowsPlanNotFound()
    {
        var api = new FakeMaxioBillingApi();
        api.FamilyProducts.Add(FakeMaxioBillingApi.Product("eshop-pro", 1));

        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(
            () => CreateService(api).SubscribeAsync(Username, "no-such-plan"));

        // No customer or subscription side effects for an invalid plan.
        Assert.Empty(api.CreateCustomerCalls);
        Assert.Empty(api.CreateSubscriptionCalls);
    }

    [Fact]
    public async Task SubscribeAsync_NullHandle_UsesFirstPlanInFamily()
    {
        var api = new FakeMaxioBillingApi();
        api.FamilyProducts.Add(FakeMaxioBillingApi.Product("first-plan", 1));
        api.FamilyProducts.Add(FakeMaxioBillingApi.Product("second-plan", 2));

        var result = await CreateService(api).SubscribeAsync(Username, null);

        Assert.True(result.WasCreated);
        var (subscriptionCall, _) = Assert.Single(api.CreateSubscriptionCalls);
        Assert.Equal("first-plan", subscriptionCall.ProductHandle);
    }

    [Fact]
    public async Task SubscribeAsync_DuplicateCustomerRace_RecoverViaLookup()
    {
        var api = new FakeMaxioBillingApi();
        api.FamilyProducts.Add(FakeMaxioBillingApi.Product("eshop-pro", 1));

        // Simulate a concurrent request winning the customer-creation race:
        // the customer exists by the time our create fails with 422.
        api.OnCreateCustomer = customer =>
        {
            api.CustomersByReference[customer.Reference!] = new MaxioCustomer
            {
                Id = 999,
                Reference = customer.Reference,
                FirstName = customer.FirstName,
                LastName = customer.LastName,
                Email = customer.Email
            };
            return new BillingApiException(422, "Reference: must be unique - that value has been taken.");
        };

        var result = await CreateService(api).SubscribeAsync(Username, "eshop-pro");

        Assert.True(result.WasCreated);
        Assert.Equal(999, result.Subscription.CustomerId);
    }

    [Fact]
    public async Task SubscribeAsync_DuplicateSubmissionRace_ReturnsWinningSubscription()
    {
        var api = new FakeMaxioBillingApi();
        api.FamilyProducts.Add(FakeMaxioBillingApi.Product("eshop-pro", 1));

        // Simulate a concurrent request winning the subscription-creation race:
        // our create comes back 409 (duplicate uniqueness token).
        api.OnCreateSubscription = subscription =>
        {
            var customer = api.CustomersByReference.Values.First();
            api.Subscriptions.Add(new MaxioSubscription
            {
                Id = 8000,
                State = "active",
                Customer = new MaxioSubscriptionCustomer { Id = customer.Id, Reference = customer.Reference },
                Product = api.FamilyProducts[0],
                ProductPriceInCents = 29900
            });
            return new BillingApiException(409, "DuplicatePrevention::DuplicateSubmissionError");
        };

        var result = await CreateService(api).SubscribeAsync(Username, "eshop-pro");

        Assert.False(result.WasCreated);
        Assert.Equal(8000, result.Subscription.Id);
    }

    [Fact]
    public async Task GetSubscriptionsAsync_NoCustomer_ReturnsEmptyWithoutCreating()
    {
        var api = new FakeMaxioBillingApi();

        var subscriptions = await CreateService(api).GetSubscriptionsAsync(Username);

        Assert.Empty(subscriptions);
        Assert.Empty(api.CreateCustomerCalls);
    }

    [Fact]
    public async Task GetSubscriptionsAsync_ReturnsMappedSubscriptions()
    {
        var api = new FakeMaxioBillingApi();
        api.FamilyProducts.Add(FakeMaxioBillingApi.Product("eshop-pro", 1));

        var service = CreateService(api);
        await service.SubscribeAsync(Username, "eshop-pro");

        var subscriptions = await service.GetSubscriptionsAsync(Username);

        var subscription = Assert.Single(subscriptions);
        Assert.Equal("active", subscription.State);
        Assert.Equal("eshop-pro", subscription.ProductHandle);
        Assert.Equal("eshop-pro", subscription.ProductName);
        Assert.Equal(29900, subscription.PriceInCents);
        Assert.Equal("remittance", subscription.PaymentCollectionMethod);
        Assert.NotNull(subscription.NextBillingDate);
    }

    [Fact]
    public async Task UnconfiguredOptions_ThrowBillingNotConfigured()
    {
        var api = new FakeMaxioBillingApi();
        var service = CreateService(api, new MaxioOptions());

        var exception = await Assert.ThrowsAsync<BillingNotConfiguredException>(() => service.GetPlansAsync());

        // Error names the missing configuration keys, never values.
        Assert.Contains("Maxio:ApiKey", exception.Message);
        Assert.Contains("Maxio:ProductFamilyHandle", exception.Message);
        Assert.Contains("Maxio:Subdomain", exception.Message);
    }

    [Fact]
    public void BuildUniquenessToken_IsDeterministicAndDistinct()
    {
        var token = MaxioSubscriptionService.BuildUniquenessToken("family", Username, "eshop-pro");

        Assert.Equal(token, MaxioSubscriptionService.BuildUniquenessToken("family", Username, "eshop-pro"));
        Assert.NotEqual(token, MaxioSubscriptionService.BuildUniquenessToken("family", "other@example.com", "eshop-pro"));
        Assert.NotEqual(token, MaxioSubscriptionService.BuildUniquenessToken("family", Username, "basic-plan"));
        Assert.NotEqual(token, MaxioSubscriptionService.BuildUniquenessToken("other-family", Username, "eshop-pro"));

        // Valid GUID format (Maxio expects a long, random-looking token).
        Assert.True(Guid.TryParse(token, out _));
    }

    private static async Task<MaxioCustomer> SeedCustomerAsync(FakeMaxioBillingApi api)
    {
        var customer = new MaxioCustomer
        {
            Id = api.NextCustomerId++,
            Reference = Username,
            FirstName = Username,
            LastName = "eShopOnWeb user",
            Email = Username
        };
        api.CustomersByReference[Username] = customer;
        return customer;
    }

    private class NoOpAppLogger<T> : IAppLogger<T>
    {
        public void LogInformation(string message, params object[] args)
        {
        }

        public void LogWarning(string message, params object[] args)
        {
        }
    }
}