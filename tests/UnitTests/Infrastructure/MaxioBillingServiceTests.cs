using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Services.Maxio;
using Microsoft.eShopWeb.Infrastructure.Services.Maxio.Models;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure;

public class MaxioBillingServiceTests
{
    private const string FamilyHandle = "demo-family";

    private readonly IMaxioBillingClient _client = Substitute.For<IMaxioBillingClient>();
    private readonly IAppLogger<MaxioBillingService> _logger = Substitute.For<IAppLogger<MaxioBillingService>>();

    private MaxioBillingService CreateService(string? familyHandle = FamilyHandle) =>
        new(_client, Options.Create(new MaxioOptions { ProductFamilyHandle = familyHandle }), _logger);

    private static MaxioProduct Product(long id, string handle, string familyHandle, bool archived = false, long priceInCents = 29900) =>
        new()
        {
            Id = id,
            Handle = handle,
            Name = handle,
            PriceInCents = priceInCents,
            Interval = 1,
            IntervalUnit = "month",
            ProductFamily = new MaxioProductFamily { Id = id - 1000, Handle = familyHandle },
            ArchivedAt = archived ? System.DateTimeOffset.UtcNow : null
        };

    private static MaxioSubscription Subscription(long id, string state, long productId, string productHandle) =>
        new()
        {
            Id = id,
            State = state,
            Product = new MaxioProduct { Id = productId, Handle = productHandle, PriceInCents = 29900, Interval = 1, IntervalUnit = "month" }
        };

    private static readonly MaxioSubscriber Subscriber = new("user-guid-1", "jane.doe@example.com");

    // ---------- GetAvailablePlansAsync ----------

    [Fact]
    public async Task GetAvailablePlans_FiltersArchivedProductsAndOtherFamilies()
    {
        _client.ListProductsAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaxioProduct>>(new List<MaxioProduct>
            {
                Product(1, "demo-pro", FamilyHandle),
                Product(2, "demo-basic", FamilyHandle, archived: true),
                Product(3, "unrelated", "other-family")
            }));

        var plans = await CreateService().GetAvailablePlansAsync();

        Assert.Single(plans);
        Assert.Equal("demo-pro", plans[0].Handle);
    }

    [Fact]
    public async Task GetAvailablePlans_WithoutFamilyConfigured_ReturnsAllNonArchived()
    {
        _client.ListProductsAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaxioProduct>>(new List<MaxioProduct>
            {
                Product(1, "demo-pro", FamilyHandle),
                Product(3, "unrelated", "other-family"),
                Product(2, "demo-basic", FamilyHandle, archived: true)
            }));

        var plans = await CreateService(familyHandle: null).GetAvailablePlansAsync();

        Assert.Equal(new[] { "demo-pro", "unrelated" }, plans.Select(p => p.Handle));
    }

    // ---------- SubscribeAsync ----------

    [Fact]
    public async Task Subscribe_CreatesCustomerWhenMissing_WithDerivedNameAndReference()
    {
        _client.ListProductsAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaxioProduct>>(new List<MaxioProduct> { Product(1, "demo-pro", FamilyHandle) }));
        _client.FindCustomerByReferenceAsync("eshop-user-guid-1", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioCustomer?>(null));
        _client.CreateCustomerAsync(Arg.Any<MaxioNewCustomer>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new MaxioCustomer { Id = 55, Reference = "eshop-user-guid-1" }));
        _client.ListCustomerSubscriptionsAsync(55, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaxioSubscription>>(new List<MaxioSubscription>()));
        _client.CreateSubscriptionAsync(Arg.Any<MaxioNewSubscription>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Subscription(900, "active", 1, "demo-pro")));

        var result = await CreateService().SubscribeAsync(Subscriber, "demo-pro", null);

        Assert.NotNull(result);
        Assert.True(result!.Created);
        Assert.Equal(900, result.Subscription.Id);

        await _client.Received(1).CreateCustomerAsync(Arg.Is<MaxioNewCustomer>(c =>
            c.Reference == "eshop-user-guid-1" &&
            c.Email == "jane.doe@example.com" &&
            c.FirstName == "Jane" &&
            c.LastName == "Doe"), Arg.Any<CancellationToken>());

        await _client.Received(1).CreateSubscriptionAsync(Arg.Is<MaxioNewSubscription>(s =>
            s.CustomerId == 55 &&
            s.ProductHandle == "demo-pro" &&
            s.PaymentCollectionMethod == "remittance"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Subscribe_ReusesExistingCustomer_WithoutCreatingAnother()
    {
        var existingCustomer = new MaxioCustomer { Id = 55, Reference = "eshop-user-guid-1" };
        _client.ListProductsAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaxioProduct>>(new List<MaxioProduct> { Product(1, "demo-pro", FamilyHandle) }));
        _client.FindCustomerByReferenceAsync("eshop-user-guid-1", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioCustomer?>(existingCustomer));
        _client.ListCustomerSubscriptionsAsync(55, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaxioSubscription>>(new List<MaxioSubscription>()));
        _client.CreateSubscriptionAsync(Arg.Any<MaxioNewSubscription>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Subscription(900, "active", 1, "demo-pro")));

        var result = await CreateService().SubscribeAsync(Subscriber, "demo-pro", null);

        Assert.True(result!.Created);
        await _client.DidNotReceive().CreateCustomerAsync(Arg.Any<MaxioNewCustomer>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Subscribe_ReturnsExistingOngoingSubscription_InsteadOfDuplicating()
    {
        var existing = Subscription(777, "active", 1, "demo-pro");
        _client.ListProductsAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaxioProduct>>(new List<MaxioProduct> { Product(1, "demo-pro", FamilyHandle) }));
        _client.FindCustomerByReferenceAsync("eshop-user-guid-1", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioCustomer?>(new MaxioCustomer { Id = 55 }));
        _client.ListCustomerSubscriptionsAsync(55, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaxioSubscription>>(new List<MaxioSubscription> { existing }));

        var result = await CreateService().SubscribeAsync(Subscriber, "demo-pro", null);

        Assert.NotNull(result);
        Assert.False(result!.Created);
        Assert.Equal(777, result.Subscription.Id);
        await _client.DidNotReceive().CreateSubscriptionAsync(Arg.Any<MaxioNewSubscription>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    [InlineData("failed_to_create")]
    [InlineData("trial_ended")]
    [InlineData("unpaid")]
    public async Task Subscribe_CreatesNewSubscription_WhenExistingOneIsEndOfLife(string state)
    {
        _client.ListProductsAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaxioProduct>>(new List<MaxioProduct> { Product(1, "demo-pro", FamilyHandle) }));
        _client.FindCustomerByReferenceAsync("eshop-user-guid-1", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioCustomer?>(new MaxioCustomer { Id = 55 }));
        _client.ListCustomerSubscriptionsAsync(55, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaxioSubscription>>(new List<MaxioSubscription>
            {
                Subscription(777, state, 1, "demo-pro")
            }));
        _client.CreateSubscriptionAsync(Arg.Any<MaxioNewSubscription>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Subscription(900, "active", 1, "demo-pro")));

        var result = await CreateService().SubscribeAsync(Subscriber, planHandle: "demo-pro", planId: null);

        Assert.True(result!.Created);
        await _client.Received(1).CreateSubscriptionAsync(Arg.Any<MaxioNewSubscription>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("active")]
    [InlineData("trialing")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("pending")]
    public async Task Subscribe_TreatsOngoingStatesAsExisting(string state)
    {
        _client.ListProductsAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaxioProduct>>(new List<MaxioProduct> { Product(1, "demo-pro", FamilyHandle) }));
        _client.FindCustomerByReferenceAsync("eshop-user-guid-1", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioCustomer?>(new MaxioCustomer { Id = 55 }));
        _client.ListCustomerSubscriptionsAsync(55, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaxioSubscription>>(new List<MaxioSubscription>
            {
                Subscription(777, state, 1, "demo-pro")
            }));

        var result = await CreateService().SubscribeAsync(Subscriber, planHandle: "demo-pro", planId: null);

        Assert.False(result!.Created);
        await _client.DidNotReceive().CreateSubscriptionAsync(Arg.Any<MaxioNewSubscription>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Subscribe_RecoverRace_WhenCustomerCreateFailsWithDuplicateReference()
    {
        var racedCustomer = new MaxioCustomer { Id = 55, Reference = "eshop-user-guid-1" };
        _client.ListProductsAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaxioProduct>>(new List<MaxioProduct> { Product(1, "demo-pro", FamilyHandle) }));

        // First lookup: not found. Create: fails with 422 (concurrent request won the race).
        // Second lookup: the customer now exists. NSubstitute has no SetupSequence; the
        // Func<CallInfo,T> Returns overloads give per-call values.
        var lookupCalls = 0;
        _client.FindCustomerByReferenceAsync("eshop-user-guid-1", Arg.Any<CancellationToken>())
            .Returns(
                _ =>
                {
                    lookupCalls++;
                    return lookupCalls == 1 ? (MaxioCustomer?)null : racedCustomer;
                },
                _ => racedCustomer);

        _client.CreateCustomerAsync(Arg.Any<MaxioNewCustomer>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<MaxioCustomer>(
                new MaxioApiException(422, new[] { "Reference: has already been taken" }, null)));

        _client.ListCustomerSubscriptionsAsync(55, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaxioSubscription>>(new List<MaxioSubscription>()));
        _client.CreateSubscriptionAsync(Arg.Any<MaxioNewSubscription>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Subscription(900, "active", 1, "demo-pro")));

        var result = await CreateService().SubscribeAsync(Subscriber, "demo-pro", null);

        Assert.True(result!.Created);
        Assert.Equal(900, result.Subscription.Id);
    }

    [Fact]
    public async Task Subscribe_ReturnsNull_WhenPlanIsNotInConfiguredFamily()
    {
        _client.ListProductsAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaxioProduct>>(new List<MaxioProduct>
            {
                Product(3, "other-plan", "other-family")
            }));

        var result = await CreateService().SubscribeAsync(Subscriber, "demo-pro", null);

        Assert.Null(result);
        await _client.DidNotReceive().CreateCustomerAsync(Arg.Any<MaxioNewCustomer>(), Arg.Any<CancellationToken>());
        await _client.DidNotReceive().CreateSubscriptionAsync(Arg.Any<MaxioNewSubscription>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Subscribe_ResolvePlanById()
    {
        _client.ListProductsAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaxioProduct>>(new List<MaxioProduct> { Product(42, "demo-pro", FamilyHandle) }));
        _client.FindCustomerByReferenceAsync("eshop-user-guid-1", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioCustomer?>(new MaxioCustomer { Id = 55 }));
        _client.ListCustomerSubscriptionsAsync(55, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaxioSubscription>>(new List<MaxioSubscription>()));
        _client.CreateSubscriptionAsync(Arg.Any<MaxioNewSubscription>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Subscription(900, "active", 42, "demo-pro")));

        var result = await CreateService().SubscribeAsync(Subscriber, planHandle: null, planId: 42);

        Assert.True(result!.Created);
        await _client.Received(1).CreateSubscriptionAsync(
            Arg.Is<MaxioNewSubscription>(s => s.ProductHandle == "demo-pro"), Arg.Any<CancellationToken>());
    }

    // ---------- GetSubscriptionsAsync ----------

    [Fact]
    public async Task GetSubscriptions_ReturnsEmpty_WhenCustomerDoesNotExist()
    {
        _client.FindCustomerByReferenceAsync("eshop-user-guid-1", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioCustomer?>(null));

        var subscriptions = await CreateService().GetSubscriptionsAsync(Subscriber);

        Assert.Empty(subscriptions);
        await _client.DidNotReceive().ListCustomerSubscriptionsAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetSubscriptions_ListsCustomerSubscriptions()
    {
        _client.FindCustomerByReferenceAsync("eshop-user-guid-1", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioCustomer?>(new MaxioCustomer { Id = 55 }));
        _client.ListCustomerSubscriptionsAsync(55, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaxioSubscription>>(new List<MaxioSubscription>
            {
                Subscription(777, "active", 1, "demo-pro"),
                Subscription(778, "canceled", 2, "demo-basic")
            }));

        var subscriptions = await CreateService().GetSubscriptionsAsync(Subscriber);

        Assert.Equal(new[] { 777L, 778L }, subscriptions.Select(s => s.Id));
    }
}