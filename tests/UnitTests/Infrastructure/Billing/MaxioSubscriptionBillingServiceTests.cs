using System.Net;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioSubscriptionBillingServiceTests
{
    private static readonly ShopperIdentity Shopper = new("demouser@microsoft.com", "demouser@microsoft.com");
    private const string CustomerReference = "eshop:demouser@microsoft.com";

    private static FakeMaxioHandler NewFake() => new FakeMaxioHandler("test-family")
        .WithProduct("pro", "Pro Plan", 29900)
        .WithProduct("basic", "Basic Plan", 2900)
        .WithProduct("card-only", "Card Plan", 1000, requireCreditCard: true)
        .WithProduct("old", "Retired Plan", 500, archived: true);

    private static MaxioSubscriptionBillingService NewService(FakeMaxioHandler fake, Action<MaxioSettings>? configure = null)
    {
        var settings = new MaxioSettings
        {
            ApiKey = "test-key",
            BaseUrl = "https://maxio.test",
            ProductFamilyHandle = "test-family",
            CatalogCacheSeconds = 0,
            OperationBudgetSeconds = 10,
            ReconcileTimeoutSeconds = 5,
        };
        configure?.Invoke(settings);

        var client = new MaxioAdvancedBillingClient(new HttpClient(fake), new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Retry = RetryOptions.Disabled(),
            Timeout = TimeSpan.FromSeconds(5),
            Server = { Production = { Us = { BaseUrl = settings.BaseUrl! } } },
        });

        return new MaxioSubscriptionBillingService(client, Options.Create(settings), new KeyedTurns(),
            NullLogger<MaxioSubscriptionBillingService>.Instance);
    }

    [Fact]
    public async Task GetPlans_lists_offered_products_of_the_configured_family()
    {
        var fake = NewFake();
        var service = NewService(fake);

        var catalog = await service.GetPlansAsync();

        Assert.False(catalog.Truncated);
        Assert.Equal(new[] { "pro", "basic", "card-only" }, catalog.Plans.Select(p => p.Handle));
        var pro = catalog.Plans.Single(p => p.Handle == "pro");
        Assert.Equal(299.00m, pro.Price);
        Assert.Equal("month", pro.IntervalUnit);
        Assert.True(catalog.Plans.Single(p => p.Handle == "card-only").RequiresPaymentMethod);
        Assert.Contains("GET /product_families/handle:test-family/products.json", fake.Requests);
    }

    [Fact]
    public async Task GetPlans_reports_a_missing_family_as_a_provider_failure()
    {
        var service = NewService(NewFake(), s => s.ProductFamilyHandle = "does-not-exist");

        var ex = await Assert.ThrowsAsync<SubscriptionBillingException>(() => service.GetPlansAsync());

        Assert.Equal(SubscriptionBillingErrorKind.ProviderFailure, ex.Kind);
    }

    [Fact]
    public async Task Subscribe_creates_customer_and_subscription_when_none_exist()
    {
        var fake = NewFake();
        var service = NewService(fake);

        var result = await service.SubscribeAsync(Shopper, "pro");

        Assert.True(result.Created);
        Assert.Equal("pro", result.Subscription.PlanHandle);
        Assert.Equal("active", result.Subscription.State);
        Assert.True(result.Subscription.IsActive);
        Assert.Equal(299.00m, result.Subscription.Price);
        Assert.NotNull(result.Subscription.NextBillingAt);

        var customer = Assert.Single(fake.Customers);
        Assert.Equal(CustomerReference, customer.Reference);
        var subscription = Assert.Single(fake.Subscriptions);
        Assert.Equal($"{CustomerReference}:pro:1", subscription.Reference);
        Assert.Equal("remittance", subscription.PaymentCollectionMethod);
    }

    [Fact]
    public async Task Subscribe_returns_the_existing_active_subscription_without_writing()
    {
        var fake = NewFake();
        var customer = fake.AddCustomer(CustomerReference, Shopper.Email!);
        var existing = fake.AddSubscription(customer.Id, "pro");
        var service = NewService(fake);

        var result = await service.SubscribeAsync(Shopper, "pro");

        Assert.False(result.Created);
        Assert.Equal(existing.Id, result.Subscription.Id);
        Assert.Equal(0, fake.Count("POST "));
    }

    [Fact]
    public async Task Concurrent_subscribes_for_one_intent_create_one_customer_and_one_subscription()
    {
        var fake = NewFake();
        fake.WriteDelay = TimeSpan.FromMilliseconds(100);
        var service = NewService(fake);

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => service.SubscribeAsync(Shopper, "pro")));

        Assert.Single(fake.Customers);
        Assert.Single(fake.Subscriptions);
        Assert.Equal(1, fake.Count("POST /subscriptions.json"));
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
        Assert.Equal(1, results.Count(r => r.Created));
    }

    [Fact]
    public async Task Subscribe_after_a_dropped_connection_settles_on_the_subscription_the_provider_created()
    {
        var fake = NewFake();
        fake.DropAfterApplying.Add("POST /subscriptions.json");
        var service = NewService(fake);

        var result = await service.SubscribeAsync(Shopper, "pro");

        Assert.Equal("pro", result.Subscription.PlanHandle);
        Assert.Single(fake.Subscriptions);
        Assert.Equal(1, fake.Count("POST /subscriptions.json"));
    }

    [Fact]
    public async Task Subscribe_after_a_dropped_customer_create_reuses_the_created_customer()
    {
        var fake = NewFake();
        fake.DropAfterApplying.Add("POST /customers.json");
        var service = NewService(fake);

        var result = await service.SubscribeAsync(Shopper, "pro");

        Assert.True(result.Subscription.IsActive);
        Assert.Single(fake.Customers);
        Assert.Equal(1, fake.Count("POST /customers.json"));
    }

    [Fact]
    public async Task Resubscribe_after_cancel_creates_a_new_subscription_with_the_next_reference()
    {
        var fake = NewFake();
        var customer = fake.AddCustomer(CustomerReference, Shopper.Email!);
        fake.AddSubscription(customer.Id, "pro", state: "canceled", reference: $"{CustomerReference}:pro:1");
        var service = NewService(fake);

        var result = await service.SubscribeAsync(Shopper, "pro");

        Assert.True(result.Created);
        Assert.Contains(fake.Subscriptions, s => s.Reference == $"{CustomerReference}:pro:2" && s.State == "active");
    }

    [Theory]
    [InlineData("nope", SubscriptionBillingErrorKind.InvalidRequest)]
    [InlineData("old", SubscriptionBillingErrorKind.InvalidRequest)]
    [InlineData("", SubscriptionBillingErrorKind.InvalidRequest)]
    [InlineData("card-only", SubscriptionBillingErrorKind.Rejected)]
    public async Task Subscribe_refuses_plans_that_are_not_on_offer_without_writing(string handle, SubscriptionBillingErrorKind expected)
    {
        var fake = NewFake();
        var service = NewService(fake);

        var ex = await Assert.ThrowsAsync<SubscriptionBillingException>(() => service.SubscribeAsync(Shopper, handle));

        Assert.Equal(expected, ex.Kind);
        Assert.Equal(0, fake.Count("POST "));
    }

    [Fact]
    public async Task Subscribe_surfaces_a_provider_refusal_with_its_messages()
    {
        var fake = NewFake();
        fake.Override = r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/subscriptions.json"
            ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
            {
                Content = new StringContent("{\"errors\":[\"No payment method was on file for the $299.00 balance\"]}", System.Text.Encoding.UTF8, "application/json"),
            }
            : null;
        var service = NewService(fake);

        var ex = await Assert.ThrowsAsync<SubscriptionBillingException>(() => service.SubscribeAsync(Shopper, "pro"));

        Assert.Equal(SubscriptionBillingErrorKind.Rejected, ex.Kind);
        Assert.Equal(422, ex.ProviderStatusCode);
        Assert.Contains("No payment method was on file for the $299.00 balance", ex.Details);
    }

    [Fact]
    public async Task Provider_credential_rejection_is_not_reported_as_the_callers_fault()
    {
        var fake = NewFake();
        fake.Override = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("HTTP Basic: Access denied.") };
        var service = NewService(fake);

        var ex = await Assert.ThrowsAsync<SubscriptionBillingException>(() => service.GetPlansAsync());

        Assert.Equal(SubscriptionBillingErrorKind.ProviderFailure, ex.Kind);
        Assert.DoesNotContain("Access denied", ex.Message);
    }

    [Fact]
    public async Task Unreachable_provider_is_reported_as_retryable()
    {
        var fake = NewFake();
        fake.Override = _ => throw new HttpRequestException("connection refused");
        var service = NewService(fake);

        var ex = await Assert.ThrowsAsync<SubscriptionBillingException>(() => service.GetPlansAsync());

        Assert.Equal(SubscriptionBillingErrorKind.Unavailable, ex.Kind);
    }

    [Fact]
    public async Task GetSubscriptions_returns_empty_and_creates_nothing_for_a_new_shopper()
    {
        var fake = NewFake();
        var service = NewService(fake);

        var subscriptions = await service.GetSubscriptionsAsync(Shopper);

        Assert.Empty(subscriptions);
        Assert.Empty(fake.Customers);
        Assert.Equal(0, fake.Count("POST "));
    }

    [Fact]
    public async Task SwitchPlan_moves_the_subscription_to_the_new_plan_immediately()
    {
        var fake = NewFake();
        var customer = fake.AddCustomer(CustomerReference, Shopper.Email!);
        var subscription = fake.AddSubscription(customer.Id, "pro");
        var service = NewService(fake);

        var result = await service.SwitchPlanAsync(Shopper, subscription.Id, "basic");

        Assert.Equal("basic", result.PlanHandle);
        Assert.Equal("basic", fake.Subscriptions.Single().ProductHandle);
        var (_, body) = Assert.Single(fake.WriteBodies);
        Assert.Contains("\"product_handle\":\"basic\"", body);
        Assert.DoesNotContain("product_change_delayed", body);
    }

    [Fact]
    public async Task SwitchPlan_to_the_current_plan_succeeds_without_writing()
    {
        var fake = NewFake();
        var customer = fake.AddCustomer(CustomerReference, Shopper.Email!);
        var subscription = fake.AddSubscription(customer.Id, "basic");
        var service = NewService(fake);

        var result = await service.SwitchPlanAsync(Shopper, subscription.Id, "basic");

        Assert.Equal("basic", result.PlanHandle);
        Assert.Equal(0, fake.Count("PUT "));
    }

    [Fact]
    public async Task SwitchPlan_of_someone_elses_subscription_is_not_found_and_writes_nothing()
    {
        var fake = NewFake();
        fake.AddCustomer(CustomerReference, Shopper.Email!);
        var other = fake.AddCustomer("eshop:someone@else.com", "someone@else.com");
        var foreign = fake.AddSubscription(other.Id, "pro");
        var service = NewService(fake);

        var ex = await Assert.ThrowsAsync<SubscriptionBillingException>(() => service.SwitchPlanAsync(Shopper, foreign.Id, "basic"));

        Assert.Equal(SubscriptionBillingErrorKind.NotFound, ex.Kind);
        Assert.Equal(0, fake.Count("PUT "));
        Assert.Equal("pro", fake.Subscriptions.Single(s => s.Id == foreign.Id).ProductHandle);
    }

    [Fact]
    public async Task SwitchPlan_of_a_canceled_subscription_is_a_conflict()
    {
        var fake = NewFake();
        var customer = fake.AddCustomer(CustomerReference, Shopper.Email!);
        var subscription = fake.AddSubscription(customer.Id, "pro", state: "canceled");
        var service = NewService(fake);

        var ex = await Assert.ThrowsAsync<SubscriptionBillingException>(() => service.SwitchPlanAsync(Shopper, subscription.Id, "basic"));

        Assert.Equal(SubscriptionBillingErrorKind.Conflict, ex.Kind);
        Assert.Equal(0, fake.Count("PUT "));
    }

    [Fact]
    public async Task Cancel_cancels_immediately_and_is_idempotent()
    {
        var fake = NewFake();
        var customer = fake.AddCustomer(CustomerReference, Shopper.Email!);
        var subscription = fake.AddSubscription(customer.Id, "pro");
        var service = NewService(fake);

        var first = await service.CancelAsync(Shopper, subscription.Id);
        var second = await service.CancelAsync(Shopper, subscription.Id);

        Assert.Equal("canceled", first.State);
        Assert.False(first.IsActive);
        Assert.Null(first.NextBillingAt);
        Assert.Equal("canceled", second.State);
        Assert.Equal(1, fake.Count("DELETE "));
        var (_, body) = Assert.Single(fake.WriteBodies);
        Assert.DoesNotContain("cancel_at_end_of_period", body);
        Assert.DoesNotContain("scheduled_cancellation_at", body);
    }

    [Fact]
    public async Task Cancel_that_the_provider_reports_as_already_canceled_returns_the_canceled_subscription()
    {
        var fake = NewFake();
        var customer = fake.AddCustomer(CustomerReference, Shopper.Email!);
        var subscription = fake.AddSubscription(customer.Id, "pro");
        // Another process cancels between our read and our write.
        fake.Override = r =>
        {
            if (r.Method != HttpMethod.Delete) return null;
            fake.Subscriptions.Single().State = "canceled";
            return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
            {
                Content = new StringContent("{\"errors\":[\"The subscription is already canceled\"]}", System.Text.Encoding.UTF8, "application/json"),
            };
        };
        var service = NewService(fake);

        var result = await service.CancelAsync(Shopper, subscription.Id);

        Assert.Equal("canceled", result.State);
    }

    [Fact]
    public void Customer_names_are_derived_from_the_email()
    {
        Assert.Equal(("Jane", "Doe"), MaxioSubscriptionBillingService.NamesFrom("jane.doe@example.com"));
        Assert.Equal(("Demouser", "Shopper"), MaxioSubscriptionBillingService.NamesFrom("demouser@microsoft.com"));
    }
}
