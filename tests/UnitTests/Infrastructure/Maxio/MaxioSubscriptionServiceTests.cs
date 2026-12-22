using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

public class MaxioSubscriptionServiceTests
{
    private const string FamilyHandle = "your-product-family";
    private const string UserId = "user-123";

    private readonly FakeMaxioClient _client = new();

    private MaxioSubscriptionService CreateService(string? familyHandle = FamilyHandle)
    {
        var options = Options.Create(new MaxioOptions { ProductFamilyHandle = familyHandle });
        return new MaxioSubscriptionService(_client, options, NullLogger<MaxioSubscriptionService>.Instance);
    }

    private static MaxioProduct Product(string handle, string familyHandle, int priceInCents, bool archived = false) => new()
    {
        Id = Math.Abs(handle.GetHashCode()) % 100000,
        Handle = handle,
        Name = handle,
        PriceInCents = priceInCents,
        Interval = 1,
        IntervalUnit = "month",
        ArchivedAt = archived ? DateTime.UtcNow : null,
        ProductFamily = new MaxioProductFamily { Id = 1, Handle = familyHandle, Name = familyHandle }
    };

    private static MaxioCustomer Customer(long id, string reference) => new()
    {
        Id = id,
        Reference = reference,
        FirstName = "Existing",
        LastName = "Customer",
        Email = "existing@example.com"
    };

    private static MaxioSubscription Subscription(long id, string reference, string state, string productHandle, long customerId) => new()
    {
        Id = id,
        Reference = reference,
        State = state,
        Product = Product(productHandle, FamilyHandle, 29900),
        Customer = Customer(customerId, $"eshop-cust-{UserId}"),
        CurrentPeriodEndsAt = new DateTime(2027, 1, 22, 0, 0, 0, DateTimeKind.Utc)
    };

    private static SubscriptionSignup Signup(string productHandle, string? firstName = null, string? lastName = null) =>
        new(UserId, "demouser@microsoft.com", "demouser@microsoft.com", productHandle, firstName, lastName);

    // ---------- GetSubscriptionPlansAsync ----------

    [Fact]
    public async Task GetSubscriptionPlans_FiltersToConfiguredFamily_ExcludesArchived_SortsByPriceAscending()
    {
        _client.Products.AddRange(new[]
        {
            Product("eshop-pro", FamilyHandle, 29900),
            Product("basic-plan", FamilyHandle, 2900),
            Product("other-family-plan", "some-other-family", 500),          // wrong family
            Product("archived-plan", FamilyHandle, 100, archived: true),     // archived
        });

        var plans = await CreateService().GetSubscriptionPlansAsync();

        // Only the two products in the configured family are returned (the wrong-family and
        // archived products are filtered out), sorted ascending by price.
        Assert.Equal(2, plans.Count);
        Assert.Equal(new[] { "basic-plan", "eshop-pro" }, plans.Select(p => p.Handle));
        Assert.DoesNotContain("other-family-plan", plans.Select(p => p.Handle));
        Assert.DoesNotContain("archived-plan", plans.Select(p => p.Handle));
        Assert.Equal(2900, plans[0].PriceInCents);
        Assert.Equal(29900, plans[1].PriceInCents);
    }

    [Fact]
    public async Task GetSubscriptionPlans_Throws_WhenProductFamilyHandleNotConfigured()
    {
        _client.Products.Add(Product("eshop-pro", FamilyHandle, 29900));

        await Assert.ThrowsAsync<InvalidOperationException>(() => CreateService(familyHandle: null).GetSubscriptionPlansAsync());
        Assert.Equal(0, _client.ListProductsCallCount); // fails before calling the API
    }

    [Fact]
    public async Task GetSubscriptionPlans_ReturnsEmpty_WhenFamilyHasNoProducts()
    {
        _client.Products.Add(Product("elsewhere", "another-family", 100));

        var plans = await CreateService().GetSubscriptionPlansAsync();

        Assert.Empty(plans);
    }

    // ---------- SubscribeAsync: customer handling ----------

    [Fact]
    public async Task Subscribe_CreatesCustomer_WhenNoneExists_WithDerivedNameAndReference()
    {
        _client.Products.Add(Product("eshop-pro", FamilyHandle, 29900));

        var result = await CreateService().SubscribeAsync(Signup("eshop-pro"));

        Assert.True(result.Created);
        Assert.Equal(1, _client.CreateCustomerCallCount);

        var request = Assert.Single(_client.CreatedCustomerRequests);
        Assert.Equal($"eshop-cust-{UserId}", request.Reference);
        Assert.Equal("demouser@microsoft.com", request.Email);
        // single-token local part -> first == last, capitalized
        Assert.Equal("Demouser", request.FirstName);
        Assert.Equal("Demouser", request.LastName);
    }

    [Fact]
    public async Task Subscribe_ReusesExistingCustomer_DoesNotCreateAnother()
    {
        _client.Products.Add(Product("eshop-pro", FamilyHandle, 29900));
        _client.Customers.Add(Customer(555, $"eshop-cust-{UserId}"));

        await CreateService().SubscribeAsync(Signup("eshop-pro"));

        Assert.Equal(0, _client.CreateCustomerCallCount);
        Assert.Empty(_client.CreatedCustomerRequests);
    }

    [Fact]
    public async Task Subscribe_DerivesCustomerName_FromDottedEmailLocalPart()
    {
        _client.Products.Add(Product("eshop-pro", FamilyHandle, 29900));
        var signup = new SubscriptionSignup(UserId, "jane.q.public@example.com", "jane.q.public@example.com", "eshop-pro");

        await CreateService().SubscribeAsync(signup);

        var request = Assert.Single(_client.CreatedCustomerRequests);
        Assert.Equal("Jane", request.FirstName);
        Assert.Equal("Q Public", request.LastName);
    }

    [Fact]
    public async Task Subscribe_PrefersExplicitNameOverride_OverDerivedName()
    {
        _client.Products.Add(Product("eshop-pro", FamilyHandle, 29900));
        var signup = new SubscriptionSignup(UserId, "demouser@microsoft.com", "demouser@microsoft.com", "eshop-pro", "Ada", "Lovelace");

        await CreateService().SubscribeAsync(signup);

        var request = Assert.Single(_client.CreatedCustomerRequests);
        Assert.Equal("Ada", request.FirstName);
        Assert.Equal("Lovelace", request.LastName);
    }

    // ---------- SubscribeAsync: subscription creation ----------

    [Fact]
    public async Task Subscribe_CreatesSubscription_WithRemittanceCollection_StableReference_AndPlanPrice()
    {
        _client.Products.Add(Product("eshop-pro", FamilyHandle, 29900));

        var result = await CreateService().SubscribeAsync(Signup("eshop-pro"));

        Assert.True(result.Created);
        Assert.Equal(1, _client.CreateSubscriptionCallCount);

        var request = Assert.Single(_client.CreatedSubscriptionRequests);
        Assert.Equal("eshop-pro", request.ProductHandle);
        Assert.Equal($"eshop-sub-{UserId}-eshop-pro", request.Reference);
        Assert.Equal("remittance", request.PaymentCollectionMethod);
        Assert.Equal(_client.Customers.Single().Id, request.CustomerId);

        // mapped result carries plan, price, state and next billing date
        Assert.Equal("eshop-pro", result.Subscription.PlanHandle);
        Assert.Equal(29900, result.Subscription.PriceInCents);
        Assert.Equal("active", result.Subscription.State);
        Assert.NotNull(result.Subscription.NextBillingAt);
    }

    [Fact]
    public async Task Subscribe_ThrowsUnknownSubscriptionPlan_WhenHandleNotOffered()
    {
        _client.Products.Add(Product("eshop-pro", FamilyHandle, 29900));

        await Assert.ThrowsAsync<UnknownSubscriptionPlanException>(() => CreateService().SubscribeAsync(Signup("no-such-plan")));
        Assert.Equal(0, _client.CreateCustomerCallCount);
        Assert.Equal(0, _client.CreateSubscriptionCallCount);
    }

    [Fact]
    public async Task Subscribe_ThrowsUnknownSubscriptionPlan_WhenProductExistsInAnotherFamily()
    {
        _client.Products.Add(Product("foreign-plan", "another-family", 100));

        await Assert.ThrowsAsync<UnknownSubscriptionPlanException>(() => CreateService().SubscribeAsync(Signup("foreign-plan")));
    }

    // ---------- SubscribeAsync: idempotency (the core requirement) ----------

    [Fact]
    public async Task Subscribe_IsIdempotent_ReturnsExistingActiveSubscription_WithoutCreatingAnything()
    {
        _client.Products.Add(Product("eshop-pro", FamilyHandle, 29900));
        _client.Customers.Add(Customer(555, $"eshop-cust-{UserId}"));
        var existing = Subscription(9001, $"eshop-sub-{UserId}-eshop-pro", "active", "eshop-pro", 555);
        _client.Subscriptions.Add(existing);

        var result = await CreateService().SubscribeAsync(Signup("eshop-pro"));

        Assert.False(result.Created);
        Assert.Equal(9001, result.Subscription.Id);
        Assert.Equal(0, _client.CreateCustomerCallCount);
        Assert.Equal(0, _client.CreateSubscriptionCallCount);
    }

    [Fact]
    public async Task Subscribe_TreatsNonTerminalStatesAsActive_ForIdempotency()
    {
        foreach (var state in new[] { "active", "trialing", "past_due", "paused", "on_hold", "assessing", "pending" })
        {
            var client = new FakeMaxioClient();
            client.Products.Add(Product("eshop-pro", FamilyHandle, 29900));
            client.Customers.Add(Customer(555, $"eshop-cust-{UserId}"));
            client.Subscriptions.Add(Subscription(9001, $"eshop-sub-{UserId}-eshop-pro", state, "eshop-pro", 555));

            var options = Options.Create(new MaxioOptions { ProductFamilyHandle = FamilyHandle });
            var service = new MaxioSubscriptionService(client, options, NullLogger<MaxioSubscriptionService>.Instance);

            var result = await service.SubscribeAsync(Signup("eshop-pro"));

            Assert.False(result.Created, $"state '{state}' should be treated as an existing subscription");
            Assert.Equal(0, client.CreateSubscriptionCallCount);
        }
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    [InlineData("failed_to_create")]
    public async Task Subscribe_CreatesFreshSubscription_WhenExistingOneIsInATerminalState(string terminalState)
    {
        _client.Products.Add(Product("eshop-pro", FamilyHandle, 29900));
        _client.Customers.Add(Customer(555, $"eshop-cust-{UserId}"));
        _client.Subscriptions.Add(Subscription(9001, $"eshop-sub-{UserId}-eshop-pro", terminalState, "eshop-pro", 555));

        var result = await CreateService().SubscribeAsync(Signup("eshop-pro"));

        Assert.True(result.Created);
        Assert.Equal(1, _client.CreateSubscriptionCallCount);
        Assert.NotEqual(9001, result.Subscription.Id);
    }

    [Fact]
    public async Task Subscribe_DoesNotReuseSubscriptionOfADifferentPlan()
    {
        _client.Products.AddRange(new[]
        {
            Product("eshop-pro", FamilyHandle, 29900),
            Product("basic-plan", FamilyHandle, 2900),
        });
        _client.Customers.Add(Customer(555, $"eshop-cust-{UserId}"));
        _client.Subscriptions.Add(Subscription(9001, $"eshop-sub-{UserId}-basic-plan", "active", "basic-plan", 555));

        var result = await CreateService().SubscribeAsync(Signup("eshop-pro"));

        Assert.True(result.Created);
        Assert.Equal(1, _client.CreateSubscriptionCallCount);
        Assert.Equal("eshop-pro", _client.CreatedSubscriptionRequests.Single().ProductHandle);
    }

    [Fact]
    public async Task Subscribe_ConcurrentCallsForSameUser_CreateExactlyOneSubscription()
    {
        _client.Products.Add(Product("eshop-pro", FamilyHandle, 29900));
        // Force the two calls to overlap at the "list subscriptions" step so that, without
        // serialization, both would see no existing subscription and both would create one.
        _client.ListSubscriptionsDelay = TimeSpan.FromMilliseconds(50);

        var signup = Signup("eshop-pro");

        // Two separate service instances (as two concurrent requests would get), sharing the
        // static per-user gate.
        var results = await Task.WhenAll(
            CreateService().SubscribeAsync(signup),
            CreateService().SubscribeAsync(signup));

        Assert.Single(_client.Subscriptions);                          // only one subscription exists
        Assert.Equal(1, _client.CreateSubscriptionCallCount);          // created only once
        Assert.Equal(1, results.Count(r => r.Created));                // exactly one reports "created"
        Assert.Equal(1, results.Count(r => !r.Created));               // exactly one reports "reused"
        Assert.Equal(results[0].Subscription.Id, results[1].Subscription.Id); // both see the same one
    }

    // ---------- SubscribeAsync: race recovery ----------

    [Fact]
    public async Task Subscribe_Recovers_WhenCustomerCreateLosesARace()
    {
        _client.Products.Add(Product("eshop-pro", FamilyHandle, 29900));
        _client.FailFirstCustomerCreateWith422 = true;

        var result = await CreateService().SubscribeAsync(Signup("eshop-pro"));

        // The fake simulated the concurrent request creating the customer, so the
        // service's re-lookup succeeds and no exception escapes.
        Assert.Equal(1, _client.CreateCustomerCallCount);
        Assert.True(result.Created);
        Assert.Equal($"eshop-cust-{UserId}", _client.Customers.Single().Reference);
    }

    [Fact]
    public async Task Subscribe_Recovers_WhenSubscriptionCreateLosesARace()
    {
        _client.Products.Add(Product("eshop-pro", FamilyHandle, 29900));
        _client.FailFirstSubscriptionCreateWith422 = true;

        var result = await CreateService().SubscribeAsync(Signup("eshop-pro"));

        Assert.Equal(1, _client.CreateSubscriptionCallCount);
        Assert.False(result.Created); // the concurrently-created subscription is returned
        Assert.Single(_client.Subscriptions);
    }

    // ---------- GetSubscriptionsAsync ----------

    [Fact]
    public async Task GetSubscriptions_ReturnsEmpty_WhenNoCustomerExists()
    {
        var subscriptions = await CreateService().GetSubscriptionsAsync(UserId);

        Assert.Empty(subscriptions);
    }

    [Fact]
    public async Task GetSubscriptions_MapsAllStates_IncludingNextBillingDate()
    {
        _client.Customers.Add(Customer(555, $"eshop-cust-{UserId}"));
        _client.Subscriptions.Add(Subscription(9001, $"eshop-sub-{UserId}-eshop-pro", "active", "eshop-pro", 555));
        _client.Subscriptions.Add(Subscription(9002, $"eshop-sub-{UserId}-basic-plan", "canceled", "basic-plan", 555));

        var subscriptions = await CreateService().GetSubscriptionsAsync(UserId);

        Assert.Equal(2, subscriptions.Count);
        var pro = subscriptions.Single(s => s.PlanHandle == "eshop-pro");
        Assert.Equal("active", pro.State);
        Assert.Equal(29900, pro.PriceInCents);
        Assert.Equal(new DateTime(2027, 1, 22, 0, 0, 0, DateTimeKind.Utc), pro.NextBillingAt);
        Assert.Equal($"eshop-sub-{UserId}-eshop-pro", pro.Reference);
    }

    [Fact]
    public async Task GetSubscriptions_GuardsAgainstEmptyUserId()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => CreateService().GetSubscriptionsAsync(" "));
    }
}