using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Models;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Maxio;

public class MaxioSubscriptionServiceTests
{
    private static readonly BillingCustomer Customer =
        new("user-id", "shopper@example.com", "Shopper", "shopper@example.com");

    [Fact]
    public async Task GetAvailablePlansAsync_ExcludesArchivedAndCardRequiredPlans()
    {
        var (client, service) = CreateService();
        client.GetProductFamilyByHandleAsync("family", Arg.Any<CancellationToken>())
            .Returns(Family(10));
        client.ListProductsAsync(10, Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new List<MaxioProductEnvelope>
            {
                Product(1, "basic-plan", false, null),
                Product(2, "eshop-pro", false, null),
                Product(3, "gold", true, null),
                Product(4, "old-plan", false, DateTimeOffset.UtcNow)
            });
        client.ListPricePointsAsync(Arg.Any<long>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(PricePoints(100));

        var plans = await service.GetAvailablePlansAsync();

        Assert.Equal(new[] { "basic-plan", "eshop-pro" }, plans.Select(plan => plan.Handle));
        Assert.All(plans, plan =>
        {
            Assert.False(plan.RequiresPaymentMethod);
            Assert.Equal(12m, plan.Price);
            Assert.Equal(100, plan.PricePointId);
        });
    }

    [Fact]
    public async Task SubscribeAsync_ReusesExistingSubscriptionWithoutCreatingOne()
    {
        var (client, service) = CreateService();
        SetupCatalog(client);
        var reference = "eshoponweb:subscription:shopper@example.com:eshop-pro";
        client.FindSubscriptionByReferenceAsync(reference, Arg.Any<CancellationToken>())
            .Returns(Subscription(77, "eshop-pro", "active"));

        var result = await service.SubscribeAsync(Customer, "eshop-pro");

        Assert.False(result.CreatedNew);
        Assert.Equal(77, result.Subscription.Id);
        Assert.Equal(299m, result.Subscription.Price);
        await client.DidNotReceive().CreateCustomerAsync(Arg.Any<MaxioCreateCustomerRequest>(), Arg.Any<CancellationToken>());
        await client.DidNotReceive().CreateSubscriptionAsync(Arg.Any<MaxioCreateSubscriptionRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubscribeAsync_CreatesCustomerAndSubscriptionWithDeterministicReferences()
    {
        var (client, service) = CreateService();
        SetupCatalog(client);
        client.FindSubscriptionByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((MaxioSubscriptionEnvelope?)null);
        client.FindCustomerByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((MaxioCustomerEnvelope?)null);
        client.CreateCustomerAsync(Arg.Any<MaxioCreateCustomerRequest>(), Arg.Any<CancellationToken>())
            .Returns(new MaxioCustomerEnvelope { Customer = new MaxioCustomerData { Id = 42 } });
        client.CreateSubscriptionAsync(Arg.Any<MaxioCreateSubscriptionRequest>(), Arg.Any<CancellationToken>())
            .Returns(Subscription(88, "eshop-pro", "active"));

        var result = await service.SubscribeAsync(Customer, "ESHOP-PRO");

        Assert.True(result.CreatedNew);
        Assert.Equal(88, result.Subscription.Id);
        await client.Received(1).CreateCustomerAsync(
            Arg.Is<MaxioCreateCustomerRequest>(request => request.Customer.Reference == "eshoponweb:user:shopper@example.com"),
            Arg.Any<CancellationToken>());
        await client.Received(1).CreateSubscriptionAsync(
            Arg.Is<MaxioCreateSubscriptionRequest>(request =>
                request.Subscription.CustomerId == 42 &&
                request.Subscription.ProductHandle == "eshop-pro" &&
                request.Subscription.ProductPricePointId == 200 &&
                request.Subscription.Reference == "eshoponweb:subscription:shopper@example.com:eshop-pro"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubscribeAsync_WhenConcurrentRequestWins_ReadsBackWinner()
    {
        var (client, service) = CreateService();
        SetupCatalog(client);
        var reference = "eshoponweb:subscription:shopper@example.com:eshop-pro";
        client.FindSubscriptionByReferenceAsync(reference, Arg.Any<CancellationToken>())
            .Returns((MaxioSubscriptionEnvelope?)null, Subscription(99, "eshop-pro", "active"), Subscription(99, "eshop-pro", "active"));
        client.FindCustomerByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((MaxioCustomerEnvelope?)null);
        client.CreateCustomerAsync(Arg.Any<MaxioCreateCustomerRequest>(), Arg.Any<CancellationToken>())
            .Returns(new MaxioCustomerEnvelope { Customer = new MaxioCustomerData { Id = 42 } });
        client.CreateSubscriptionAsync(Arg.Any<MaxioCreateSubscriptionRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<MaxioSubscriptionEnvelope>>(_ => throw new MaxioApiException(
                HttpStatusCode.UnprocessableEntity, "Reference: must be unique - that value has been taken.", "subscriptions.json"));

        var result = await service.SubscribeAsync(Customer, "eshop-pro");

        Assert.False(result.CreatedNew);
        Assert.Equal(99, result.Subscription.Id);
    }

    [Fact]
    public async Task GetSubscriptionsAsync_WhenCustomerDoesNotExist_ReturnsEmpty()
    {
        var (client, service) = CreateService();
        client.FindCustomerByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((MaxioCustomerEnvelope?)null);

        var subscriptions = await service.GetSubscriptionsAsync(Customer);

        Assert.Empty(subscriptions);
        await client.DidNotReceive().ListCustomerSubscriptionsAsync(Arg.Any<long>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    private static (IMaxioApiClient Client, MaxioSubscriptionService Service) CreateService()
    {
        var client = Substitute.For<IMaxioApiClient>();
        var settings = Options.Create(new MaxioSettings { ProductFamilyHandle = "family" });
        var service = new MaxioSubscriptionService(client, settings, Substitute.For<ILogger<MaxioSubscriptionService>>());
        return (client, service);
    }

    private static void SetupCatalog(IMaxioApiClient client)
    {
        client.GetProductFamilyByHandleAsync("family", Arg.Any<CancellationToken>()).Returns(Family(10));
        client.ListProductsAsync(10, Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new List<MaxioProductEnvelope> { Product(1, "basic-plan", false, null), Product(2, "eshop-pro", false, null) });
        client.ListPricePointsAsync(1, Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(PricePoints(100));
        client.ListPricePointsAsync(2, Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(PricePoints(200));
    }

    private static MaxioProductFamilyEnvelope Family(long id) => new()
    {
        ProductFamily = new MaxioProductFamilyData { Id = id, Handle = "family" }
    };

    private static MaxioProductEnvelope Product(long id, string handle, bool requiresCard, DateTimeOffset? archivedAt) => new()
    {
        Product = new MaxioProductData
        {
            Id = id,
            Handle = handle,
            Name = handle,
            PriceInCents = 1200,
            RequireCreditCard = requiresCard,
            ArchivedAt = archivedAt,
            Interval = 1,
            IntervalUnit = "month"
        }
    };

    private static MaxioPricePointListEnvelope PricePoints(long id) => new()
    {
        PricePoints = new List<MaxioPricePointData>
        {
            new() { Id = id, PriceInCents = 1200, Interval = 1, IntervalUnit = "month", Type = "default" }
        }
    };

    private static MaxioSubscriptionEnvelope Subscription(long id, string handle, string state) => new()
    {
        Subscription = new MaxioSubscriptionData
        {
            Id = id,
            State = state,
            Product = new MaxioProductData { Handle = handle, Name = handle },
            ProductPriceInCents = handle == "eshop-pro" ? 29900 : 2900,
            CurrentPeriodEndsAt = DateTimeOffset.UtcNow.AddMonths(1),
            CreatedAt = DateTimeOffset.UtcNow
        }
    };
}
