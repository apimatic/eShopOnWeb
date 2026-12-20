using System.Net;
using Microsoft.eShopWeb.ApplicationCore.Models.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Services.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure;

public class MaxioBillingServiceTests
{
    private const string FamilyHandle = "test-family";
    private const string OwnerReference = "eshop-web:demo@example.com";

    private readonly IMaxioClient _client = Substitute.For<IMaxioClient>();
    private readonly MaxioBillingService _service;

    public MaxioBillingServiceTests()
    {
        _service = new MaxioBillingService(
            _client,
            Options.Create(new MaxioOptions { ProductFamilyHandle = FamilyHandle }),
            NullLogger<MaxioBillingService>.Instance);
    }

    [Fact]
    public async Task Lists_only_active_plans_in_the_configured_family()
    {
        _client.GetProductFamilyByHandleAsync(FamilyHandle)
            .Returns(Task.FromResult<MaxioProductFamily?>(new MaxioProductFamily { Id = 1, Handle = FamilyHandle }));
        _client.ListProductsAsync().Returns(Task.FromResult<IReadOnlyList<MaxioProduct>>(new[]
        {
            Product("pro", FamilyHandle, 29900),
            Product("basic", FamilyHandle, 2900),
            Product("archived", FamilyHandle, 1000, archivedAt: "2025-01-01T00:00:00Z"),
            Product("other-family", "someone-else", 5000)
        }));

        var plans = await _service.GetAvailablePlansAsync();

        Assert.Equal(new[] { "basic", "pro" }, plans.Select(p => p.Handle).ToArray());
        Assert.Equal(299m, plans.Single(p => p.Handle == "pro").Price);
        Assert.Equal("month", plans[0].IntervalUnit);
    }

    [Fact]
    public async Task Subscribe_returns_existing_subscription_without_creating_anything()
    {
        var existing = Subscription("eshop-web:demo@example.com:eshop-pro");
        _client.GetProductFamilyByHandleAsync(FamilyHandle)
            .Returns(Task.FromResult<MaxioProductFamily?>(new MaxioProductFamily { Id = 1, Handle = FamilyHandle }));
        _client.ListProductsAsync().Returns(Task.FromResult<IReadOnlyList<MaxioProduct>>(new[] { Product("eshop-pro", FamilyHandle) }));
        _client.GetSubscriptionByReferenceAsync(existing.Reference!).Returns(Task.FromResult<MaxioSubscription?>(existing));

        var result = await _service.SubscribeAsync(Owner(), "eshop-pro");

        Assert.Equal(existing.Id, result.Id);
        await _client.DidNotReceive().GetCustomerByReferenceAsync(Arg.Any<string>());
        await _client.DidNotReceive().CreateCustomerAsync(Arg.Any<MaxioCreateCustomerRequest>());
        await _client.DidNotReceive().CreateSubscriptionAsync(Arg.Any<MaxioCreateSubscriptionRequest>());
    }

    [Fact]
    public async Task Subscribe_creates_customer_once_and_uses_stable_references()
    {
        var customer = new MaxioCustomer { Id = 42, Reference = OwnerReference };
        var created = Subscription("eshop-web:demo@example.com:eshop-pro", 77);
        _client.GetProductFamilyByHandleAsync(FamilyHandle)
            .Returns(Task.FromResult<MaxioProductFamily?>(new MaxioProductFamily { Id = 1, Handle = FamilyHandle }));
        _client.ListProductsAsync().Returns(Task.FromResult<IReadOnlyList<MaxioProduct>>(new[] { Product("eshop-pro", FamilyHandle) }));
        _client.GetSubscriptionByReferenceAsync(created.Reference!).Returns(Task.FromResult<MaxioSubscription?>(null));
        _client.GetCustomerByReferenceAsync(OwnerReference).Returns(Task.FromResult<MaxioCustomer?>(null));
        _client.CreateCustomerAsync(Arg.Any<MaxioCreateCustomerRequest>()).Returns(Task.FromResult(customer));
        _client.CreateSubscriptionAsync(Arg.Any<MaxioCreateSubscriptionRequest>()).Returns(Task.FromResult(created));

        var result = await _service.SubscribeAsync(Owner(), "ESHOP-PRO");

        await _client.Received(1).CreateCustomerAsync(Arg.Is<MaxioCreateCustomerRequest>(r =>
            r.Customer.Reference == OwnerReference
            && r.Customer.Email == "demo@example.com"
            && r.Customer.FirstName == "Demo"));
        await _client.Received(1).CreateSubscriptionAsync(Arg.Is<MaxioCreateSubscriptionRequest>(r =>
            r.Subscription.ProductHandle == "eshop-pro"
            && r.Subscription.CustomerId == 42
            && r.Subscription.Reference == "eshop-web:demo@example.com:eshop-pro"
            && r.Subscription.PaymentCollectionMethod == "remittance"));
        Assert.Equal("active", result.State);
        Assert.Equal(299m, result.Price);
        Assert.Equal("Pro Plan", result.PlanName);
        Assert.Equal(42, result.CustomerId);
        Assert.NotNull(result.NextBillingDate);
    }

    [Fact]
    public async Task Subscribe_recovers_from_concurrent_customer_and_subscription_creation()
    {
        var customer = new MaxioCustomer { Id = 42, Reference = OwnerReference };
        var existing = Subscription("eshop-web:demo@example.com:eshop-pro", 77);
        var unprocessable = new MaxioApiException(HttpStatusCode.UnprocessableEntity, "test", new[] { "duplicate" }, "{}");

        _client.GetProductFamilyByHandleAsync(FamilyHandle)
            .Returns(Task.FromResult<MaxioProductFamily?>(new MaxioProductFamily { Id = 1, Handle = FamilyHandle }));
        _client.ListProductsAsync().Returns(Task.FromResult<IReadOnlyList<MaxioProduct>>(new[] { Product("eshop-pro", FamilyHandle) }));
        _client.GetSubscriptionByReferenceAsync(existing.Reference!)
            .Returns(Task.FromResult<MaxioSubscription?>(null), Task.FromResult<MaxioSubscription?>(existing));
        _client.GetCustomerByReferenceAsync(OwnerReference)
            .Returns(Task.FromResult<MaxioCustomer?>(null), Task.FromResult<MaxioCustomer?>(customer));
        _client.CreateCustomerAsync(Arg.Any<MaxioCreateCustomerRequest>())
            .Returns(Task.FromException<MaxioCustomer>(unprocessable));
        _client.CreateSubscriptionAsync(Arg.Any<MaxioCreateSubscriptionRequest>())
            .Returns(Task.FromException<MaxioSubscription>(unprocessable));

        var result = await _service.SubscribeAsync(Owner(), "eshop-pro");

        Assert.Equal(77, result.Id);
        await _client.Received(2).GetCustomerByReferenceAsync(OwnerReference);
        await _client.Received(2).GetSubscriptionByReferenceAsync(existing.Reference!);
    }

    [Fact]
    public async Task Subscribe_rejects_a_plan_outside_the_configured_family()
    {
        _client.GetProductFamilyByHandleAsync(FamilyHandle)
            .Returns(Task.FromResult<MaxioProductFamily?>(new MaxioProductFamily { Id = 1, Handle = FamilyHandle }));
        _client.ListProductsAsync().Returns(Task.FromResult<IReadOnlyList<MaxioProduct>>(new[] { Product("outside", "other-family") }));

        var exception = await Assert.ThrowsAsync<MaxioBillingException>(() => _service.SubscribeAsync(Owner(), "outside"));

        Assert.Equal(404, exception.StatusCode);
        await _client.DidNotReceive().CreateSubscriptionAsync(Arg.Any<MaxioCreateSubscriptionRequest>());
    }

    [Fact]
    public async Task My_subscriptions_are_empty_without_a_maxio_customer()
    {
        _client.GetCustomerByReferenceAsync(OwnerReference).Returns(Task.FromResult<MaxioCustomer?>(null));

        var result = await _service.GetSubscriptionsAsync(Owner());

        Assert.Empty(result);
        await _client.DidNotReceive().ListCustomerSubscriptionsAsync(Arg.Any<int>());
    }

    [Fact]
    public async Task My_subscriptions_include_only_eshop_references()
    {
        _client.GetCustomerByReferenceAsync(OwnerReference)
            .Returns(Task.FromResult<MaxioCustomer?>(new MaxioCustomer { Id = 42 }));
        _client.ListCustomerSubscriptionsAsync(42).Returns(Task.FromResult<IReadOnlyList<MaxioSubscription>>(new[]
        {
            Subscription("eshop-web:demo@example.com:eshop-pro", 1),
            Subscription("some-other-app:demo@example.com", 2)
        }));

        var result = await _service.GetSubscriptionsAsync(Owner());

        Assert.Single(result);
        Assert.Equal("eshop-web:demo@example.com:eshop-pro", result[0].Reference);
    }

    private static SubscriptionOwner Owner() => new(OwnerReference, "demo@example.com", "Demo", "User");

    private static MaxioProduct Product(string handle, string familyHandle, long price = 1000, string? archivedAt = null) => new()
    {
        Handle = handle,
        Name = handle == "eshop-pro" ? "Pro Plan" : handle,
        PriceInCents = price,
        Interval = 1,
        IntervalUnit = "month",
        ArchivedAt = archivedAt,
        ProductFamily = new MaxioProductFamily { Id = 1, Handle = familyHandle },
        ProductPricePointName = "Default"
    };

    private static MaxioSubscription Subscription(string reference, int id = 10) => new()
    {
        Id = id,
        Reference = reference,
        State = "active",
        ProductPriceInCents = 29900,
        CurrentPeriodEndsAt = "2030-01-01T00:00:00Z",
        ActivatedAt = "2029-12-01T00:00:00Z",
        Product = Product("eshop-pro", FamilyHandle, 29900),
        Customer = new MaxioCustomer { Id = 42 }
    };
}
