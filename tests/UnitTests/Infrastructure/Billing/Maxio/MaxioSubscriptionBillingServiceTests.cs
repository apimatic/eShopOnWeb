using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio.Dto;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing.Maxio;

public class MaxioSubscriptionBillingServiceTests
{
    private const string TestFamilyHandle = "eshop-subscribe";
    private const string TestReference = "demouser@microsoft.com";
    private const string TestPlanHandle = "eshop-pro";

    private readonly FakeMaxioApiClient _apiClient = new();
    private readonly MaxioSubscriptionBillingService _service;

    public MaxioSubscriptionBillingServiceTests()
    {
        // Baseline: the site accepts signups without a payment method on file.
        // Individual tests opt into the "payment method required" emulation.
        _apiClient.SiteRequiresPaymentMethodAtSignup = false;
        var options = Options.Create(new MaxioOptions { ProductFamilyHandle = TestFamilyHandle });
        var logger = Substitute.For<IAppLogger<MaxioSubscriptionBillingService>>();
        _service = new MaxioSubscriptionBillingService(_apiClient, options, logger);
    }

    private static SubscriptionEnrollmentRequest Enrollment(string planHandle = TestPlanHandle) => new()
    {
        CustomerReference = TestReference,
        CustomerEmail = "demouser@microsoft.com",
        CustomerFirstName = "Demouser",
        CustomerLastName = "Microsoft",
        PlanHandle = planHandle
    };

    private static MaxioProduct Product(string handle, string name, int priceInCents, DateTimeOffset? archivedAt = null) => new()
    {
        Id = Math.Abs(handle.GetHashCode()) % 100000,
        Handle = handle,
        Name = name,
        PriceInCents = priceInCents,
        Interval = 1,
        IntervalUnit = "month",
        RequireCreditCard = false,
        Taxable = false,
        ArchivedAt = archivedAt,
        ProductFamily = new MaxioProductFamily { Id = 1, Handle = TestFamilyHandle, Name = "eShopSubscribe" }
    };

    [Fact]
    public async Task ListPlansAsync_MapsProductsAndExcludesArchived()
    {
        _apiClient.FamilyProducts.Add(Product("eshop-pro", "Pro Plan", 29900));
        _apiClient.FamilyProducts.Add(Product("basic-plan", "Basic Plan", 2900));
        _apiClient.FamilyProducts.Add(Product("old-plan", "Old Plan", 1000, DateTimeOffset.UtcNow));

        var plans = (await _service.ListPlansAsync()).ToList();

        Assert.Equal(2, plans.Count);
        Assert.DoesNotContain(plans, plan => plan.Handle == "old-plan");

        var pro = plans.Single(plan => plan.Handle == "eshop-pro");
        Assert.Equal("Pro Plan", pro.Name);
        Assert.Equal(29900, pro.PriceInCents);
        Assert.Equal(1, pro.Interval);
        Assert.Equal("month", pro.IntervalUnit);
        Assert.Equal(TestFamilyHandle, pro.ProductFamilyHandle);
    }

    [Fact]
    public async Task EnrollAsync_CreatesCustomerAndSubscriptionWhenNeitherExists()
    {
        var result = await _service.EnrollAsync(Enrollment());

        Assert.True(result.Created);
        Assert.Equal(1, _apiClient.CreateCustomerCalls);
        Assert.Equal(1, _apiClient.CreateSubscriptionCalls);

        Assert.Equal(TestReference, _apiClient.LastCreateCustomer!.Reference);
        Assert.Equal("demouser@microsoft.com", _apiClient.LastCreateCustomer.Email);

        Assert.Equal(TestPlanHandle, _apiClient.LastCreateSubscription!.ProductHandle);
        Assert.Equal(result.Customer.Id, _apiClient.LastCreateSubscription.CustomerId);

        Assert.Equal("active", result.Subscription.State);
        Assert.Equal(TestPlanHandle, result.Subscription.PlanHandle);
        Assert.NotNull(result.Subscription.CurrentPeriodEndsAt);
        Assert.Equal(TestReference, result.Customer.Reference);
    }

    [Fact]
    public async Task EnrollAsync_ReusesExistingCustomerWithoutCreatingAnother()
    {
        var existingCustomer = new MaxioCustomer { Id = 42, Reference = TestReference, Email = "demouser@microsoft.com" };
        _apiClient.Customers[TestReference] = existingCustomer;

        var result = await _service.EnrollAsync(Enrollment());

        Assert.Equal(0, _apiClient.CreateCustomerCalls);
        Assert.Equal(42, result.Customer.Id);
        Assert.True(result.Created);
        Assert.Equal(1, _apiClient.CreateSubscriptionCalls);
        Assert.Equal(42, _apiClient.LastCreateSubscription!.CustomerId);
    }

    [Fact]
    public async Task EnrollAsync_IsIdempotent_ReturnsExistingLiveSubscriptionWithoutCreatingDuplicate()
    {
        // First enrollment creates the subscription.
        var first = await _service.EnrollAsync(Enrollment());
        Assert.True(first.Created);

        // Second enrollment (e.g. a double-click) must return the same subscription.
        var second = await _service.EnrollAsync(Enrollment());

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Equal(1, _apiClient.CreateSubscriptionCalls);
        Assert.Equal(1, _apiClient.CreateCustomerCalls);
    }

    [Fact]
    public async Task EnrollAsync_CreatesNewSubscriptionWhenExistingOneIsCanceled()
    {
        var first = await _service.EnrollAsync(Enrollment());
        Assert.True(first.Created);

        // Simulate the subscription being canceled in Maxio.
        var customer = _apiClient.Customers[TestReference];
        var subscriptions = _apiClient.Subscriptions[customer.Id];
        subscriptions.Clear();
        subscriptions.Add(new MaxioSubscription
        {
            Id = 999,
            State = "canceled",
            Product = new MaxioProduct { Handle = TestPlanHandle, Name = "Pro Plan" }
        });

        var result = await _service.EnrollAsync(Enrollment());

        Assert.True(result.Created);
        Assert.Equal(2, _apiClient.CreateSubscriptionCalls);
        Assert.NotEqual(999, result.Subscription.Id);
    }

    [Fact]
    public async Task EnrollAsync_AllowsSeparateSubscriptionToDifferentPlan()
    {
        await _service.EnrollAsync(Enrollment("eshop-pro"));

        var result = await _service.EnrollAsync(Enrollment("basic-plan"));

        Assert.True(result.Created);
        Assert.Equal(2, _apiClient.CreateSubscriptionCalls);
        Assert.Equal("basic-plan", _apiClient.LastCreateSubscription!.ProductHandle);
    }

    [Fact]
    public async Task EnrollAsync_RefetchesCustomerWhenCreateLosesDuplicateReferenceRace()
    {
        var winner = new MaxioCustomer { Id = 77, Reference = TestReference, Email = "demouser@microsoft.com" };

        // A concurrent request creates the customer first: our create call fails with 422,
        // and the winner customer becomes visible to the follow-up lookup.
        _apiClient.CustomerCreateException = new MaxioApiException(
            HttpStatusCode.UnprocessableEntity, new[] { "Reference: has already been taken." });
        _apiClient.CustomerToAppearAfterConflict = winner;

        var result = await _service.EnrollAsync(Enrollment());

        Assert.Equal(77, result.Customer.Id);
        Assert.True(result.Created);
        Assert.Equal(77, _apiClient.LastCreateSubscription!.CustomerId);
    }

    [Fact]
    public async Task EnrollAsync_PropagatesCreateFailureWhenCustomerStillNotFoundAfterConflict()
    {
        _apiClient.CustomerCreateException = new MaxioApiException(
            HttpStatusCode.UnprocessableEntity, new[] { "Email address: is invalid." });

        await Assert.ThrowsAsync<MaxioApiException>(() => _service.EnrollAsync(Enrollment()));
        Assert.Equal(0, _apiClient.CreateSubscriptionCalls);
    }

    [Fact]
    public async Task EnrollAsync_RetriesWithRemittanceWhenNoPaymentMethodIsOnFile()
    {
        // The fake site rejects automatic-collection signups ("No payment method was on file").
        _apiClient.SiteRequiresPaymentMethodAtSignup = true;

        var result = await _service.EnrollAsync(Enrollment());

        Assert.True(result.Created);
        Assert.Equal("remittance", _apiClient.LastCreateSubscription!.PaymentCollectionMethod);
        Assert.Equal(2, _apiClient.CreateSubscriptionCalls);
    }

    [Fact]
    public async Task EnrollAsync_DoesNotForceRemittanceWhenSiteAcceptsAutomaticSignup()
    {
        _apiClient.SiteRequiresPaymentMethodAtSignup = false;

        var result = await _service.EnrollAsync(Enrollment());

        Assert.True(result.Created);
        Assert.Null(_apiClient.LastCreateSubscription!.PaymentCollectionMethod);
        Assert.Equal(1, _apiClient.CreateSubscriptionCalls);
    }

    [Fact]
    public async Task EnrollAsync_ThrowsWhenPlanHandleIsMissing()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _service.EnrollAsync(Enrollment(" ")));
        Assert.Equal(0, _apiClient.CreateCustomerCalls);
    }

    [Fact]
    public async Task ListSubscriptionsAsync_ReturnsEmptyWhenCustomerDoesNotExist()
    {
        var subscriptions = await _service.ListSubscriptionsAsync("never-seen-user");

        Assert.Empty(subscriptions);
        Assert.Equal(0, _apiClient.ListCustomerSubscriptionsCalls);
    }

    [Fact]
    public async Task ListSubscriptionsAsync_MapsAllCustomerSubscriptions()
    {
        await _service.EnrollAsync(Enrollment("eshop-pro"));

        var subscriptions = (await _service.ListSubscriptionsAsync(TestReference)).ToList();

        Assert.Single(subscriptions);
        Assert.Equal(TestPlanHandle, subscriptions[0].PlanHandle);
        Assert.Equal("Pro Plan", subscriptions[0].PlanName);
        Assert.Equal("active", subscriptions[0].State);
        Assert.Equal(29900, subscriptions[0].PriceInCents);
        Assert.NotNull(subscriptions[0].CurrentPeriodEndsAt);
    }
}