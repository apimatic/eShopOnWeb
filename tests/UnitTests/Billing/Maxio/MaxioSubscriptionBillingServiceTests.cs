using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Billing.Maxio;

public class MaxioSubscriptionBillingServiceTests
{
    private const string UserKey = "demouser@microsoft.com";
    private const string ExpectedReference = "eshop-user-demouser@microsoft.com";

    private readonly FakeMaxioBillingApi _api = new();
    private readonly MaxioSubscriptionBillingService _service;

    public MaxioSubscriptionBillingServiceTests()
    {
        _service = new MaxioSubscriptionBillingService(
            _api,
            Options.Create(new MaxioOptions { ProductFamilyHandle = "eshop-subscribe" }));
    }

    private static SubscriptionRequest NewRequest(string? planHandle = "eshop-pro") => new()
    {
        UserKey = UserKey,
        Email = UserKey,
        PlanHandle = planHandle,
    };

    [Fact]
    public async Task Subscribe_CreatesCustomerAndSubscription_OnFirstUse()
    {
        var result = await _service.SubscribeAsync(NewRequest());

        Assert.Equal(1, _api.CreatedCustomers.Count);
        Assert.Equal(ExpectedReference, _api.CreatedCustomers[0].Reference);
        Assert.Equal(1, _api.CreatedSubscriptions.Count);
        Assert.Equal("eshop-pro", _api.CreatedSubscriptions[0].Request.ProductHandle);
        Assert.Equal("invoice", _api.CreatedSubscriptions[0].Request.PaymentCollectionMethod);

        Assert.Equal("active", result.State);
        Assert.Equal("eshop-pro", result.PlanHandle);
        Assert.Equal(29900, result.PriceInCents);
        Assert.NotNull(result.NextBillingAt);
        Assert.Equal(ExpectedReference, result.CustomerReference);
    }

    [Fact]
    public async Task Subscribe_UsesDefaultPlanHandle_WhenNotSpecified()
    {
        await _service.SubscribeAsync(NewRequest(planHandle: null));

        Assert.Equal(SubscriptionRequest.DefaultPlanHandle, _api.CreatedSubscriptions[0].Request.ProductHandle);
    }

    [Fact]
    public async Task Subscribe_ReusesExistingCustomer_OnSecondCall()
    {
        await _service.SubscribeAsync(NewRequest());
        var callsAfterFirst = _api.Calls.Count(c => c == "create-customer");

        await _service.SubscribeAsync(NewRequest("basic-plan"));

        // Second call found the customer by reference and the live eshop-pro subscription
        // was not duplicated; only the new plan was created.
        Assert.Equal(1, callsAfterFirst);
        Assert.Equal(1, _api.CreatedCustomers.Count);
        Assert.Equal(2, _api.CreatedSubscriptions.Count);
        Assert.Equal("basic-plan", _api.CreatedSubscriptions[1].Request.ProductHandle);
    }

    [Fact]
    public async Task Subscribe_ReturnsExistingSubscription_InsteadOfDuplicating()
    {
        var existing = new MaxioSubscription
        {
            Id = 42,
            State = "active",
            ProductPriceInCents = 29900,
            CurrentPeriodEndsAt = DateTimeOffset.UtcNow.AddDays(15),
            Product = new MaxioProduct { Handle = "eshop-pro", Name = "Pro Plan", Interval = 1, IntervalUnit = "month" },
            Customer = new MaxioCustomer { Id = 7, Reference = ExpectedReference },
        };
        _api.CustomersByReference[ExpectedReference] = new MaxioCustomer { Id = 7, Reference = ExpectedReference };
        _api.Subscriptions.Add(existing);

        var result = await _service.SubscribeAsync(NewRequest());

        Assert.Empty(_api.CreatedCustomers);
        Assert.Empty(_api.CreatedSubscriptions);
        Assert.Equal(42, result.Id);
        Assert.Equal("eshop-pro", result.PlanHandle);
    }

    [Fact]
    public async Task Subscribe_CreatesNewSubscription_WhenPreviousOneIsCanceled()
    {
        _api.CustomersByReference[ExpectedReference] = new MaxioCustomer { Id = 7, Reference = ExpectedReference };
        _api.Subscriptions.Add(new MaxioSubscription
        {
            Id = 42,
            State = "canceled",
            Product = new MaxioProduct { Handle = "eshop-pro" },
            Customer = new MaxioCustomer { Id = 7, Reference = ExpectedReference },
        });

        var result = await _service.SubscribeAsync(NewRequest());

        Assert.Single(_api.CreatedSubscriptions);
        Assert.NotEqual(42, result.Id);
    }

    [Fact]
    public async Task Subscribe_RecoversFromDuplicateSubmission_WhenRacingRequestCreatedSubscription()
    {
        // The pre-check list sees nothing; the create hits the duplicate-prevention window;
        // the reconciliation list sees the subscription the racing request created.
        _api.EmptyListsForFirstNCalls = 1;
        _api.RejectNextSubscriptionCreatesWithDuplicate = 1;
        _api.Subscriptions.Add(new MaxioSubscription
        {
            Id = 99,
            State = "active",
            Product = new MaxioProduct { Handle = "eshop-pro" },
            Customer = new MaxioCustomer { Id = 7, Reference = ExpectedReference },
        });

        var result = await _service.SubscribeAsync(NewRequest());

        Assert.Single(_api.CreatedSubscriptions); // only the rejected attempt
        Assert.Equal(99, result.Id);
    }

    [Fact]
    public async Task Subscribe_RetriesWithFreshToken_WhenDuplicateSubmissionCreatedNothing()
    {
        // Pre-check list empty; first create rejected (409); the reconciliation polls also
        // see nothing; the retry uses a brand-new token and succeeds.
        _api.EmptyListsForFirstNCalls = 4; // guard list + 3 reconciliation polls
        _api.RejectNextSubscriptionCreatesWithDuplicate = 1;

        var result = await _service.SubscribeAsync(NewRequest());

        Assert.Equal(2, _api.CreatedSubscriptions.Count);
        Assert.NotEqual(_api.CreatedSubscriptions[0].UniquenessToken, _api.CreatedSubscriptions[1].UniquenessToken);
        Assert.Equal(1, result.Id);
    }

    [Fact]
    public async Task Subscribe_ReLooksUpCustomer_WhenCreateLosesReferenceRace()
    {
        // The winning customer of the race appears between the failed create and the re-lookup.
        _api.FailNextCustomerCreateWithDuplicateReference = true;
        _api.CustomerAppearingOnDuplicateReference = new MaxioCustomer { Id = 55, Reference = ExpectedReference };

        var result = await _service.SubscribeAsync(NewRequest());

        Assert.Equal(1, _api.CreatedCustomers.Count);   // our losing create attempt
        Assert.Equal(55, _api.CreatedSubscriptions[0].Request.CustomerId);
        Assert.Equal(ExpectedReference, result.CustomerReference);
    }

    [Fact]
    public async Task GetSubscriptions_ReturnsEmpty_WhenUserHasNoCustomer()
    {
        var result = await _service.GetSubscriptionsAsync(UserKey);

        Assert.Empty(result);
        Assert.Contains($"lookup:{ExpectedReference}", _api.Calls);
        Assert.DoesNotContain("create-customer", _api.Calls);
    }

    [Fact]
    public async Task GetSubscriptions_ListsAllCustomerSubscriptions()
    {
        _api.CustomersByReference[ExpectedReference] = new MaxioCustomer { Id = 7, Reference = ExpectedReference };
        _api.Subscriptions.Add(new MaxioSubscription { Id = 1, State = "active", Product = new MaxioProduct { Handle = "eshop-pro" } });
        _api.Subscriptions.Add(new MaxioSubscription { Id = 2, State = "canceled", Product = new MaxioProduct { Handle = "basic-plan" } });

        var result = await _service.GetSubscriptionsAsync(UserKey);

        Assert.Equal(2, result.Count);
        Assert.Equal(new[] { 1, 2 }, result.Select(s => s.Id).OrderBy(id => id));
    }

    [Fact]
    public async Task GetSubscriptionPlans_FiltersArchivedAndHandlelessProducts()
    {
        _api.Products.Add(new MaxioProduct { Handle = "eshop-pro", Name = "Pro Plan", PriceInCents = 29900, Interval = 1, IntervalUnit = "month" });
        _api.Products.Add(new MaxioProduct { Handle = "old-plan", Name = "Old", ArchivedAt = DateTimeOffset.UtcNow });
        _api.Products.Add(new MaxioProduct { Handle = null, Name = "No handle" });

        var plans = await _service.GetSubscriptionPlansAsync();

        var plan = Assert.Single(plans);
        Assert.Equal("eshop-pro", plan.Handle);
        Assert.Equal(29900, plan.PriceInCents);
        Assert.Equal("month", plan.IntervalUnit);
    }

    [Fact]
    public async Task GetSubscriptionPlans_ThrowsWhenProductFamilyNotConfigured()
    {
        var service = new MaxioSubscriptionBillingService(
            _api,
            Options.Create(new MaxioOptions()));

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetSubscriptionPlansAsync());
    }
}