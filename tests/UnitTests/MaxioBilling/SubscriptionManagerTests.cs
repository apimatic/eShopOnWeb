using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.Specification;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.MaxioBilling;
using Microsoft.eShopWeb.MaxioBilling.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.MaxioBilling;

public class SubscriptionManagerTests
{
    private const string FamilyHandle = "test-family";
    private const string CustomerReference = "eshop-user-1";
    private const string SubscriptionReference = "eshopsub-user-1-eshop-pro-g1";

    private readonly IMaxioBillingClient _client = Substitute.For<IMaxioBillingClient>();
    private readonly IRepository<UserSubscription> _repository = Substitute.For<IRepository<UserSubscription>>();

    private static readonly SubscriptionUserInfo User = new("user-1", "user@example.com");

    public SubscriptionManagerTests()
    {
        _repository
            .ListAsync(Arg.Any<ISpecification<UserSubscription>>(), Arg.Any<CancellationToken>())
            .Returns(new List<UserSubscription>());
    }

    private SubscriptionManager CreateManager(string collectionMethod = "remittance") =>
        new(
            _client,
            _repository,
            Options.Create(new MaxioOptions
            {
                ApiKey = "test-key",
                Subdomain = "test-site",
                ProductFamilyHandle = FamilyHandle,
                PaymentCollectionMethod = collectionMethod,
            }),
            NullLogger<SubscriptionManager>.Instance);

    private static MaxioProduct Plan(string handle = "eshop-pro", string familyHandle = FamilyHandle, long id = 7126957) => new()
    {
        Id = id,
        Handle = handle,
        Name = handle,
        PriceInCents = 29900,
        Interval = 1,
        IntervalUnit = "month",
        ProductFamily = new MaxioProductFamilyRef { Id = 3023074, Handle = familyHandle },
    };

    private static MaxioCustomer Customer(long id = 555, string reference = CustomerReference) => new()
    {
        Id = id,
        Reference = reference,
        Email = "user@example.com",
    };

    private static MaxioSubscription WireSubscription(
        long id = 999,
        string state = "active",
        string reference = SubscriptionReference,
        MaxioProduct? product = null) => new()
    {
        Id = id,
        State = state,
        Reference = reference,
        Currency = "USD",
        ProductPriceInCents = 29900,
        Product = product ?? Plan(),
    };

    private void ArrangeExistingPlan(string handle = "eshop-pro")
    {
        _client
            .GetPlanByHandleAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Plan(handle));
    }

    private void ArrangeExistingCustomer()
    {
        _client
            .FindCustomerByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Customer());
    }

    private void ArrangeNoSubscriptionFound()
    {
        _client
            .FindSubscriptionByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((MaxioSubscription?)null);
    }

    // ---------------------------------------------------------------------
    // Happy path
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Subscribe_CreatesCustomerAndSubscription_WhenNothingExists()
    {
        ArrangeExistingPlan();
        _client
            .FindCustomerByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((MaxioCustomer?)null);

        MaxioCustomerToCreate? capturedCustomer = null;
        _client
            .CreateCustomerAsync(Arg.Any<MaxioCustomerToCreate>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capturedCustomer = call.Arg<MaxioCustomerToCreate>();
                return Customer();
            });

        ArrangeNoSubscriptionFound();

        MaxioSubscriptionToCreate? capturedSubscription = null;
        string? capturedToken = null;
        _client
            .CreateSubscriptionAsync(Arg.Any<MaxioSubscriptionToCreate>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capturedSubscription = call.Arg<MaxioSubscriptionToCreate>();
                capturedToken = call.Arg<string>();
                return WireSubscription();
            });

        var outcome = await CreateManager().SubscribeAsync(User, "eshop-pro");

        Assert.True(outcome.Created);
        Assert.Equal(999, outcome.Subscription.Id);
        Assert.Equal(555, outcome.MaxioCustomerId);

        Assert.NotNull(capturedCustomer);
        Assert.Equal(CustomerReference, capturedCustomer!.Reference);
        Assert.Equal("user@example.com", capturedCustomer.Email);
        Assert.Equal("user", capturedCustomer.FirstName);
        Assert.Equal("user", capturedCustomer.LastName);

        Assert.NotNull(capturedSubscription);
        Assert.Equal("eshop-pro", capturedSubscription!.ProductHandle);
        Assert.Equal(555, capturedSubscription.CustomerId);
        Assert.Equal("remittance", capturedSubscription.PaymentCollectionMethod);
        Assert.Equal(SubscriptionReference, capturedSubscription.Reference);

        Assert.False(string.IsNullOrWhiteSpace(capturedToken));
        Assert.True(Guid.TryParse(capturedToken, out _));

        await _repository.Received(1).AddAsync(Arg.Any<UserSubscription>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Subscribe_UsesConfiguredPaymentCollectionMethod()
    {
        ArrangeExistingPlan();
        ArrangeExistingCustomer();
        ArrangeNoSubscriptionFound();

        MaxioSubscriptionToCreate? captured = null;
        _client
            .CreateSubscriptionAsync(Arg.Any<MaxioSubscriptionToCreate>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                captured = call.Arg<MaxioSubscriptionToCreate>();
                return WireSubscription(id: 1);
            });

        await CreateManager(collectionMethod: "automatic").SubscribeAsync(User, "eshop-pro");

        Assert.Equal("automatic", captured!.PaymentCollectionMethod);
    }

    // ---------------------------------------------------------------------
    // Idempotency
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Subscribe_ReturnsExistingActiveSubscription_WithoutCreating()
    {
        ArrangeExistingPlan();
        ArrangeExistingCustomer();
        _client
            .FindSubscriptionByReferenceAsync(Arg.Is<string>(r => r == SubscriptionReference), Arg.Any<CancellationToken>())
            .Returns(WireSubscription());

        var outcome = await CreateManager().SubscribeAsync(User, "eshop-pro");

        Assert.False(outcome.Created);
        Assert.Equal(999, outcome.Subscription.Id);
        await _client.DidNotReceive().CreateSubscriptionAsync(Arg.Any<MaxioSubscriptionToCreate>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Subscribe_ResolvesReferenceConflict_WhenConcurrentCreateWon()
    {
        ArrangeExistingPlan();
        ArrangeExistingCustomer();
        _client
            .FindSubscriptionByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((MaxioSubscription?)null, WireSubscription());
        _client
            .CreateSubscriptionAsync(Arg.Any<MaxioSubscriptionToCreate>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new MaxioApiException(422, new[] { "Reference: must be unique - that value has been taken." }, "create subscription"));

        var outcome = await CreateManager().SubscribeAsync(User, "eshop-pro");

        Assert.False(outcome.Created);
        Assert.Equal(999, outcome.Subscription.Id);
    }

    [Fact]
    public async Task Subscribe_ResolvesDuplicateToken_WhenCreateConflicts()
    {
        ArrangeExistingPlan();
        ArrangeExistingCustomer();
        _client
            .FindSubscriptionByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((MaxioSubscription?)null, WireSubscription());
        _client
            .CreateSubscriptionAsync(Arg.Any<MaxioSubscriptionToCreate>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new MaxioApiException(409, new[] { "DuplicatePrevention::DuplicateSubmissionError" }, "create subscription"));

        var outcome = await CreateManager().SubscribeAsync(User, "eshop-pro");

        Assert.False(outcome.Created);
        Assert.Equal(999, outcome.Subscription.Id);
    }

    [Fact]
    public async Task Subscribe_AdvancesGeneration_WhenExistingSubscriptionIsCanceled()
    {
        ArrangeExistingPlan();
        ArrangeExistingCustomer();
        _client
            .FindSubscriptionByReferenceAsync(Arg.Is<string>(r => r.EndsWith("-g1")), Arg.Any<CancellationToken>())
            .Returns(WireSubscription(state: "canceled", reference: "eshopsub-user-1-eshop-pro-g1"));
        _client
            .FindSubscriptionByReferenceAsync(Arg.Is<string>(r => r.EndsWith("-g2")), Arg.Any<CancellationToken>())
            .Returns((MaxioSubscription?)null);

        MaxioSubscriptionToCreate? captured = null;
        _client
            .CreateSubscriptionAsync(Arg.Any<MaxioSubscriptionToCreate>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                captured = call.Arg<MaxioSubscriptionToCreate>();
                return WireSubscription(id: 1000, reference: "eshopsub-user-1-eshop-pro-g2");
            });

        var outcome = await CreateManager().SubscribeAsync(User, "eshop-pro");

        Assert.True(outcome.Created);
        Assert.Equal("eshopsub-user-1-eshop-pro-g2", captured!.Reference);
    }

    [Fact]
    public async Task Subscribe_ResolvesCustomerConflict_WhenConcurrentCustomerCreateWon()
    {
        ArrangeExistingPlan();
        _client
            .FindCustomerByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((MaxioCustomer?)null, Customer(id: 777));
        _client
            .CreateCustomerAsync(Arg.Any<MaxioCustomerToCreate>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new MaxioApiException(422, new[] { "Reference: must be unique - that value has been taken." }, "create customer"));
        ArrangeNoSubscriptionFound();
        _client
            .CreateSubscriptionAsync(Arg.Any<MaxioSubscriptionToCreate>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => WireSubscription(product: Plan()));

        var outcome = await CreateManager().SubscribeAsync(User, "eshop-pro");

        Assert.True(outcome.Created);
        Assert.Equal(777, outcome.MaxioCustomerId);
    }

    // ---------------------------------------------------------------------
    // Plan validation
    // ---------------------------------------------------------------------

    [Fact]
    public async Task Subscribe_ThrowsPlanNotFound_WhenHandleUnknown()
    {
        _client
            .GetPlanByHandleAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((MaxioProduct?)null);

        await Assert.ThrowsAsync<PlanNotFoundException>(() => CreateManager().SubscribeAsync(User, "nope"));
    }

    [Fact]
    public async Task Subscribe_ThrowsPlanNotFound_WhenPlanIsArchived()
    {
        var plan = Plan();
        plan.ArchivedAt = DateTimeOffset.UtcNow;
        _client
            .GetPlanByHandleAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(plan);

        await Assert.ThrowsAsync<PlanNotFoundException>(() => CreateManager().SubscribeAsync(User, "eshop-pro"));
    }

    [Fact]
    public async Task Subscribe_ThrowsPlanNotFound_WhenPlanBelongsToAnotherFamily()
    {
        _client
            .GetPlanByHandleAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Plan(familyHandle: "other-family"));

        await Assert.ThrowsAsync<PlanNotFoundException>(() => CreateManager().SubscribeAsync(User, "eshop-pro"));
    }

    // ---------------------------------------------------------------------
    // Listing
    // ---------------------------------------------------------------------

    [Fact]
    public async Task ListPlans_MapsProducts()
    {
        _client
            .GetPlansAsync(Arg.Any<CancellationToken>())
            .Returns(new List<MaxioProduct>
            {
                Plan(),
                Plan(handle: "basic-plan", id: 7126958),
            });

        var plans = await CreateManager().ListPlansAsync();

        Assert.Equal(2, plans.Count);
        Assert.Equal("eshop-pro", plans[0].Handle);
        Assert.Equal(29900, plans[0].PriceInCents);
        Assert.Equal("month", plans[0].IntervalUnit);
        Assert.Equal("basic-plan", plans[1].Handle);
    }

    [Theory]
    [InlineData("jane.doe@contoso.com", "jane", "doe")]
    [InlineData("demouser@microsoft.com", "demouser", "demouser")]
    [InlineData("john-ronald.doe@contoso.com", "john", "doe")]
    [InlineData(null, "eshop user", "eshop user")]
    public void SplitNameFromEmail_DerivesNames(string? email, string expectedFirst, string expectedLast)
    {
        var (first, last) = SubscriptionManager.SplitNameFromEmail(email);

        Assert.Equal(expectedFirst, first);
        Assert.Equal(expectedLast, last);
    }

    [Fact]
    public async Task ListMySubscriptions_ReturnsEmpty_WhenUserHasNoCustomer()
    {
        _client
            .FindCustomerByReferenceAsync(Arg.Is<string>(r => r == CustomerReference), Arg.Any<CancellationToken>())
            .Returns((MaxioCustomer?)null);

        var subscriptions = await CreateManager().ListMySubscriptionsAsync(User);

        Assert.Empty(subscriptions);
    }

    [Fact]
    public async Task ListMySubscriptions_ReturnsMappedSubscriptions()
    {
        ArrangeExistingCustomer();
        _client
            .ListCustomerSubscriptionsAsync(Arg.Is<long>(id => id == 555), Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription>
            {
                WireSubscription(),
            });

        var subscriptions = await CreateManager().ListMySubscriptionsAsync(User);

        Assert.Single(subscriptions);
        Assert.Equal(999, subscriptions[0].Id);
        Assert.Equal("active", subscriptions[0].State);
        Assert.Equal("eshop-pro", subscriptions[0].PlanHandle);
        Assert.Equal(29900, subscriptions[0].PriceInCents);

        await _repository.Received(1).AddAsync(Arg.Any<UserSubscription>(), Arg.Any<CancellationToken>());
    }
}