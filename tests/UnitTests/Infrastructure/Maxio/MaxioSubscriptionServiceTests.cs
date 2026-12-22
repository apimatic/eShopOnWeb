using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.Infrastructure.Maxio.Models;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

/// <summary>
/// Verifies the idempotent subscribe orchestration: customer ensured exactly once, existing
/// enrollments reused, create-conflict (422) races resolved without duplicates, and the
/// card-less payment collection method chosen per the site's billing architecture.
/// </summary>
public class MaxioSubscriptionServiceTests
{
    private const string UserName = "demouser@microsoft.com";
    private const string PlanHandle = "eshop-pro";
    private const string CustomerReference = "eshopweb-customer-demouser@microsoft.com";
    private const string SubscriptionReference = "eshopweb-subscription-demouser@microsoft.com-eshop-pro";

    private static readonly SubscriptionSignupInfo Signup = new(
        UserName: UserName,
        Email: UserName,
        FirstName: "demouser",
        LastName: "eShopOnWeb");

    private readonly IMaxioBillingClient _client = Substitute.For<IMaxioBillingClient>();
    private readonly MaxioSubscriptionService _service;

    public MaxioSubscriptionServiceTests()
    {
        var options = Options.Create(new MaxioOptions
        {
            ApiKey = "unit-test-api-key",
            Subdomain = "acme",
            ProductFamilyHandle = "test-family"
        });
        _service = new MaxioSubscriptionService(_client, options, NullLogger<MaxioSubscriptionService>.Instance);
    }

    private static MaxioCustomer Customer(int id = 7) => new()
    {
        Id = id,
        FirstName = "demouser",
        LastName = "eShopOnWeb",
        Email = UserName,
        Reference = CustomerReference
    };

    private static MaxioSubscription Subscription(int id, string state, string productHandle = PlanHandle) => new()
    {
        Id = id,
        State = state,
        ProductPriceInCents = 29900,
        CurrentPeriodEndsAt = new DateTime(2027, 1, 22, 0, 0, 0, DateTimeKind.Utc),
        CreatedAt = new DateTime(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc),
        Product = new MaxioProduct
        {
            Id = 7126957,
            Name = "Pro Plan",
            Handle = productHandle,
            PriceInCents = 29900,
            Interval = 1,
            IntervalUnit = "month"
        }
    };

    private void SetupNewUser(bool relationshipInvoicing = true)
    {
        _client.FindCustomerByReferenceAsync(CustomerReference, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioCustomer?>(null));
        _client.CreateCustomerAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Customer()));
        _client.ListCustomerSubscriptionsAsync(7, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaxioSubscription>>(Array.Empty<MaxioSubscription>()));
        _client.GetSiteAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new MaxioSite { RelationshipInvoicingEnabled = relationshipInvoicing, DefaultPaymentCollectionMethod = "automatic" }));
    }

    [Fact]
    public async Task SubscribeCreatesCustomerAndSubscriptionForNewUser()
    {
        SetupNewUser();
        _client.CreateSubscriptionAsync(PlanHandle, 7, SubscriptionReference, "remittance", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Subscription(99, "active")));

        var result = await _service.SubscribeAsync(Signup, PlanHandle);

        Assert.Equal(99, result.Id);
        Assert.Equal("active", result.State);
        Assert.Equal(PlanHandle, result.PlanHandle);
        Assert.Equal(29900, result.PriceInCents);
        Assert.Equal(new DateTime(2027, 1, 22, 0, 0, 0, DateTimeKind.Utc), result.NextBillingDate);

        await _client.Received(1).CreateCustomerAsync("demouser", "eShopOnWeb", UserName, CustomerReference, Arg.Any<CancellationToken>());
        await _client.Received(1).CreateSubscriptionAsync(PlanHandle, 7, SubscriptionReference, "remittance", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubscribeUsesInvoiceCollectionOnLegacyStatementsSites()
    {
        SetupNewUser(relationshipInvoicing: false);
        _client.CreateSubscriptionAsync(PlanHandle, 7, SubscriptionReference, "invoice", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Subscription(99, "active")));

        var result = await _service.SubscribeAsync(Signup, PlanHandle);

        Assert.Equal(99, result.Id);
        await _client.Received(1).CreateSubscriptionAsync(PlanHandle, 7, SubscriptionReference, "invoice", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubscribeReusesExistingCustomerWithoutCreatingOne()
    {
        _client.FindCustomerByReferenceAsync(CustomerReference, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioCustomer?>(Customer()));
        _client.ListCustomerSubscriptionsAsync(7, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaxioSubscription>>(Array.Empty<MaxioSubscription>()));
        _client.GetSiteAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new MaxioSite { RelationshipInvoicingEnabled = true }));
        _client.CreateSubscriptionAsync(PlanHandle, 7, SubscriptionReference, "remittance", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Subscription(99, "active")));

        await _service.SubscribeAsync(Signup, PlanHandle);

        await _client.DidNotReceive().CreateCustomerAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubscribeReturnsExistingEnrollmentWithoutCreatingDuplicate()
    {
        _client.FindCustomerByReferenceAsync(CustomerReference, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioCustomer?>(Customer()));
        _client.ListCustomerSubscriptionsAsync(7, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaxioSubscription>>(new[] { Subscription(99, "active") }));

        var result = await _service.SubscribeAsync(Signup, PlanHandle);

        Assert.Equal(99, result.Id);
        await _client.DidNotReceive().CreateSubscriptionAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("active")]
    [InlineData("trialing")]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("suspended")]
    [InlineData("unpaid")]
    public async Task SubscribeTreatsLiveProblemAndPausedStatesAsExistingEnrollment(string state)
    {
        _client.FindCustomerByReferenceAsync(CustomerReference, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioCustomer?>(Customer()));
        _client.ListCustomerSubscriptionsAsync(7, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaxioSubscription>>(new[] { Subscription(99, state) }));

        var result = await _service.SubscribeAsync(Signup, PlanHandle);

        Assert.Equal(99, result.Id);
        await _client.DidNotReceive().CreateSubscriptionAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    [InlineData("failed_to_create")]
    [InlineData("trial_ended")]
    public async Task SubscribeCreatesNewSubscriptionWhenPreviousEnrollmentIsEndOfLife(string state)
    {
        SetupNewUser();
        _client.ListCustomerSubscriptionsAsync(7, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaxioSubscription>>(new[] { Subscription(99, state) }));
        _client.CreateSubscriptionAsync(PlanHandle, 7, SubscriptionReference, "remittance", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Subscription(100, "active")));

        var result = await _service.SubscribeAsync(Signup, PlanHandle);

        Assert.Equal(100, result.Id);
        await _client.Received(1).CreateSubscriptionAsync(PlanHandle, 7, SubscriptionReference, "remittance", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubscribeIgnoresEnrollmentsInOtherPlans()
    {
        SetupNewUser();
        _client.ListCustomerSubscriptionsAsync(7, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaxioSubscription>>(new[] { Subscription(99, "active", "basic-plan") }));
        _client.CreateSubscriptionAsync(PlanHandle, 7, SubscriptionReference, "remittance", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Subscription(100, "active")));

        var result = await _service.SubscribeAsync(Signup, PlanHandle);

        Assert.Equal(100, result.Id);
    }

    [Fact]
    public async Task SubscribeResolvesConcurrentCreateConflictByReturningTheWinner()
    {
        SetupNewUser();
        _client.CreateSubscriptionAsync(PlanHandle, 7, SubscriptionReference, "remittance", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<MaxioSubscription>(new MaxioApiException(422, "conflict", new[] { "Reference: has already been taken" })));
        _client.FindSubscriptionByReferenceAsync(SubscriptionReference, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioSubscription?>(Subscription(99, "active")));

        var result = await _service.SubscribeAsync(Signup, PlanHandle);

        Assert.Equal(99, result.Id);
        await _client.Received(1).CreateSubscriptionAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubscribeCreatesWithoutReferenceWhenEndOfLifeSubscriptionHoldsIt()
    {
        SetupNewUser();
        _client.CreateSubscriptionAsync(PlanHandle, 7, SubscriptionReference, "remittance", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<MaxioSubscription>(new MaxioApiException(422, "conflict", new[] { "Reference: has already been taken" })));
        _client.FindSubscriptionByReferenceAsync(SubscriptionReference, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioSubscription?>(Subscription(99, "canceled")));
        _client.CreateSubscriptionAsync(PlanHandle, 7, null, "remittance", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Subscription(100, "active")));

        var result = await _service.SubscribeAsync(Signup, PlanHandle);

        Assert.Equal(100, result.Id);
        await _client.Received(1).CreateSubscriptionAsync(PlanHandle, 7, null, "remittance", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubscribeRethrowsUnrelated422WhenNoReferenceHolderExists()
    {
        SetupNewUser();
        _client.CreateSubscriptionAsync(PlanHandle, 7, SubscriptionReference, "remittance", Arg.Any<CancellationToken>())
            .Returns(Task.FromException<MaxioSubscription>(new MaxioApiException(422, "Product handle: is invalid", new[] { "Product handle: is invalid" })));
        _client.FindSubscriptionByReferenceAsync(SubscriptionReference, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioSubscription?>(null));

        await Assert.ThrowsAsync<MaxioApiException>(() => _service.SubscribeAsync(Signup, PlanHandle));
    }

    [Fact]
    public async Task SubscribeResolvesConcurrentCustomerCreationConflict()
    {
        _client.FindCustomerByReferenceAsync(CustomerReference, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioCustomer?>(null), Task.FromResult<MaxioCustomer?>(Customer(42)));
        _client.CreateCustomerAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<MaxioCustomer>(new MaxioApiException(422, "Reference: has already been taken", new[] { "Reference: has already been taken" })));
        _client.ListCustomerSubscriptionsAsync(42, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaxioSubscription>>(Array.Empty<MaxioSubscription>()));
        _client.GetSiteAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new MaxioSite { RelationshipInvoicingEnabled = true }));
        _client.CreateSubscriptionAsync(PlanHandle, 42, SubscriptionReference, "remittance", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Subscription(99, "active")));

        var result = await _service.SubscribeAsync(Signup, PlanHandle);

        Assert.Equal(99, result.Id);
        await _client.Received(2).FindCustomerByReferenceAsync(CustomerReference, Arg.Any<CancellationToken>());
        await _client.Received(1).CreateSubscriptionAsync(PlanHandle, 42, SubscriptionReference, "remittance", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubscribeRejectsEmptyPlanHandle()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _service.SubscribeAsync(Signup, " "));
    }

    [Fact]
    public async Task GetPlansListsActiveHandleBearingProductsAndSkipsArchivedOnes()
    {
        _client.ListProductsAsync("test-family", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaxioProduct>>(new[]
            {
                new MaxioProduct { Id = 1, Name = "Pro Plan", Handle = "eshop-pro", PriceInCents = 29900, Interval = 1, IntervalUnit = "month", RequireCreditCard = false },
                new MaxioProduct { Id = 2, Name = "Basic Plan", Handle = "basic-plan", PriceInCents = 2900, Interval = 1, IntervalUnit = "month", RequireCreditCard = false },
                new MaxioProduct { Id = 3, Name = "Old Plan", Handle = "old-plan", PriceInCents = 100, ArchivedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) },
                new MaxioProduct { Id = 4, Name = "Handleless", Handle = null, PriceInCents = 500 }
            }));

        var plans = await _service.GetPlansAsync();

        Assert.Equal(2, plans.Count);
        Assert.Equal("eshop-pro", plans[0].Handle);
        Assert.Equal(29900, plans[0].PriceInCents);
        Assert.Equal("basic-plan", plans[1].Handle);
    }

    [Fact]
    public async Task GetPlansThrowsConfigurationExceptionWhenFamilyHandleMissing()
    {
        var service = new MaxioSubscriptionService(
            _client,
            Options.Create(new MaxioOptions { ApiKey = "k", Subdomain = "acme" }),
            NullLogger<MaxioSubscriptionService>.Instance);

        var ex = await Assert.ThrowsAsync<MaxioConfigurationException>(() => service.GetPlansAsync());

        Assert.Contains("Maxio:ProductFamilyHandle", ex.Message);
    }

    [Fact]
    public async Task GetSubscriptionsReturnsEmptyListWhenUserHasNoCustomerYet()
    {
        _client.FindCustomerByReferenceAsync(CustomerReference, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioCustomer?>(null));

        var subscriptions = await _service.GetSubscriptionsAsync(Signup);

        Assert.Empty(subscriptions);
        await _client.DidNotReceive().ListCustomerSubscriptionsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetSubscriptionsReturnsAllStatesForExistingCustomer()
    {
        _client.FindCustomerByReferenceAsync(CustomerReference, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioCustomer?>(Customer()));
        _client.ListCustomerSubscriptionsAsync(7, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<MaxioSubscription>>(new[]
            {
                Subscription(99, "active"),
                Subscription(98, "canceled")
            }));

        var subscriptions = await _service.GetSubscriptionsAsync(Signup);

        Assert.Equal(2, subscriptions.Count);
        Assert.Equal("active", subscriptions[0].State);
        Assert.Equal("canceled", subscriptions[1].State);
    }
}