using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

public class MaxioSubscriptionServiceTests
{
    private static readonly EshopUser TestUser =
        new("identity-guid-1", "demouser@microsoft.com", "demouser@microsoft.com");

    private const string CustomerReference = "eshop-user-demouser@microsoft.com";

    private readonly IMaxioClient _client = Substitute.For<IMaxioClient>();

    private MaxioSubscriptionService CreateService() => new(
        _client,
        Options.Create(new MaxioOptions { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "eshop-subscribe" }),
        NullLogger<MaxioSubscriptionService>.Instance);

    private static MaxioCustomer Customer(long id = 42) => new() { Id = id, Reference = CustomerReference };

    private static MaxioSubscription Subscription(long id, string productHandle, string state) => new()
    {
        Id = id,
        State = state,
        Product = new MaxioProduct { Id = 10, Handle = productHandle, Name = productHandle }
    };

    [Fact]
    public async Task GetPlans_ResolvesConfiguredFamilyByHandleAndListsItsPlans()
    {
        _client.FindProductFamilyByHandleAsync("eshop-subscribe", Arg.Any<CancellationToken>())
            .Returns(new MaxioProductFamily { Id = 3026731, Handle = "eshop-subscribe" });
        _client.ListPlansAsync(3026731, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioProduct> { new() { Id = 1, Handle = "eshop-pro" } });

        var plans = await CreateService().GetPlansAsync();

        Assert.Single(plans);
        await _client.Received(1).ListPlansAsync(3026731, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetPlans_ThrowsNotFoundWhenFamilyMissing()
    {
        _client.FindProductFamilyByHandleAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((MaxioProductFamily?)null);

        await Assert.ThrowsAsync<MaxioApiException>(() => CreateService().GetPlansAsync());
    }

    [Fact]
    public async Task Subscribe_CreatesCustomerWhenNoneExists()
    {
        _client.FindCustomerByReferenceAsync(CustomerReference, Arg.Any<CancellationToken>())
            .Returns((MaxioCustomer?)null);
        _client.CreateCustomerAsync(Arg.Any<MaxioCustomerRequest>(), Arg.Any<CancellationToken>())
            .Returns(Customer());
        _client.ListCustomerSubscriptionsAsync(42, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription>());
        _client.CreateSubscriptionAsync(Arg.Any<MaxioSubscriptionRequest>(), Arg.Any<CancellationToken>())
            .Returns(Subscription(99, "eshop-pro", "active"));

        var result = await CreateService().SubscribeAsync(TestUser, "eshop-pro");

        Assert.Equal(99, result.Id);
        await _client.Received(1).CreateCustomerAsync(Arg.Is<MaxioCustomerRequest>(r =>
            r.Reference == CustomerReference &&
            r.Email == "demouser@microsoft.com" &&
            !string.IsNullOrWhiteSpace(r.FirstName) &&
            !string.IsNullOrWhiteSpace(r.LastName)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Subscribe_ReusesExistingCustomerWithoutCreating()
    {
        _client.FindCustomerByReferenceAsync(CustomerReference, Arg.Any<CancellationToken>())
            .Returns(Customer());
        _client.ListCustomerSubscriptionsAsync(42, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription>());
        _client.CreateSubscriptionAsync(Arg.Any<MaxioSubscriptionRequest>(), Arg.Any<CancellationToken>())
            .Returns(Subscription(99, "eshop-pro", "active"));

        await CreateService().SubscribeAsync(TestUser, "eshop-pro");

        await _client.DidNotReceive().CreateCustomerAsync(Arg.Any<MaxioCustomerRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Subscribe_ReturnsExistingActiveSubscriptionWithoutCreatingDuplicate()
    {
        _client.FindCustomerByReferenceAsync(CustomerReference, Arg.Any<CancellationToken>())
            .Returns(Customer());
        _client.ListCustomerSubscriptionsAsync(42, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription> { Subscription(55, "eshop-pro", "active") });

        var result = await CreateService().SubscribeAsync(TestUser, "eshop-pro");

        Assert.Equal(55, result.Id);
        await _client.DidNotReceive().CreateSubscriptionAsync(Arg.Any<MaxioSubscriptionRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Subscribe_DoesNotTreatActiveSubscriptionOfOtherPlanAsDuplicate()
    {
        _client.FindCustomerByReferenceAsync(CustomerReference, Arg.Any<CancellationToken>())
            .Returns(Customer());
        _client.ListCustomerSubscriptionsAsync(42, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription> { Subscription(55, "basic-plan", "active") });
        _client.CreateSubscriptionAsync(Arg.Any<MaxioSubscriptionRequest>(), Arg.Any<CancellationToken>())
            .Returns(Subscription(99, "eshop-pro", "active"));

        var result = await CreateService().SubscribeAsync(TestUser, "eshop-pro");

        Assert.Equal(99, result.Id);
        await _client.Received(1).CreateSubscriptionAsync(
            Arg.Is<MaxioSubscriptionRequest>(r => r.ProductHandle == "eshop-pro"),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    public async Task Subscribe_CreatesNewSubscriptionWhenPreviousOneIsTerminal(string terminalState)
    {
        _client.FindCustomerByReferenceAsync(CustomerReference, Arg.Any<CancellationToken>())
            .Returns(Customer());
        _client.ListCustomerSubscriptionsAsync(42, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription> { Subscription(55, "eshop-pro", terminalState) });
        _client.CreateSubscriptionAsync(Arg.Any<MaxioSubscriptionRequest>(), Arg.Any<CancellationToken>())
            .Returns(Subscription(99, "eshop-pro", "active"));

        var result = await CreateService().SubscribeAsync(TestUser, "eshop-pro");

        Assert.Equal(99, result.Id);
    }

    [Fact]
    public async Task Subscribe_SendsConfiguredPaymentCollectionMethodAndMetafields()
    {
        _client.FindCustomerByReferenceAsync(CustomerReference, Arg.Any<CancellationToken>())
            .Returns(Customer());
        _client.ListCustomerSubscriptionsAsync(42, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription>());
        _client.CreateSubscriptionAsync(Arg.Any<MaxioSubscriptionRequest>(), Arg.Any<CancellationToken>())
            .Returns(Subscription(99, "eshop-pro", "active"));

        await CreateService().SubscribeAsync(TestUser, "eshop-pro");

        await _client.Received(1).CreateSubscriptionAsync(Arg.Is<MaxioSubscriptionRequest>(r =>
            r.CustomerId == 42 &&
            r.PaymentCollectionMethod == "remittance" &&
            r.Reference == $"{CustomerReference}-eshop-pro" &&
            r.Metafields!["eshop_user_id"] == "identity-guid-1"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetSubscriptions_ReturnsEmptyWhenUserHasNoMaxioCustomer()
    {
        _client.FindCustomerByReferenceAsync(CustomerReference, Arg.Any<CancellationToken>())
            .Returns((MaxioCustomer?)null);

        var subscriptions = await CreateService().GetSubscriptionsAsync(TestUser);

        Assert.Empty(subscriptions);
        await _client.DidNotReceive().ListCustomerSubscriptionsAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetSubscriptions_ListsCustomerSubscriptions()
    {
        _client.FindCustomerByReferenceAsync(CustomerReference, Arg.Any<CancellationToken>())
            .Returns(Customer());
        _client.ListCustomerSubscriptionsAsync(42, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription> { Subscription(55, "eshop-pro", "active") });

        var subscriptions = await CreateService().GetSubscriptionsAsync(TestUser);

        Assert.Single(subscriptions);
        Assert.Equal(55, subscriptions[0].Id);
    }
}