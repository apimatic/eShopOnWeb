using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Subscriptions;

public sealed class SubscriptionServiceTests
{
    private const string UserKey = "eshop-user:1";
    private const string Email = "demouser@microsoft.com";

    private static SubscriptionService Service(IMaxioGateway gateway, CatalogContext context) =>
        new(gateway, context,
            Options.Create(new MaxioOptions { ProductFamilyHandle = "eshop-subscribe" }),
            NullLogger<SubscriptionService>.Instance);

    private static CatalogContext NewContext() =>
        new(new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private static IMaxioGateway CatalogGateway(int customerId = 7, int subscriptionId = 11)
    {
        var gateway = Substitute.For<IMaxioGateway>();
        gateway.ListProductFamiliesAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<ProductFamilyResponse>>(
                new[] { new ProductFamilyResponse { ProductFamily = new ProductFamily { Handle = "eshop-subscribe" } } }));
        gateway.ListProductsAsync("eshop-subscribe", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<(IReadOnlyList<ProductResponse> Items, bool Truncated)>(
                (new[] { new ProductResponse { Product = new Product
                {
                    Handle = "eshop-pro", Name = "Pro Plan", PriceInCents = 29900,
                    ProductPricePointHandle = "pp"
                } } }, false)));
        gateway.ListPricePointsAsync("eshop-pro", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<(IReadOnlyList<ProductPricePoint> Items, bool Truncated)>(
                (new[] { new ProductPricePoint
                {
                    Handle = "pp", PriceInCents = 29900, Type = PricePointType.Default
                } }, false)));
        gateway.FindCustomerAsync(UserKey, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<CustomerResponse?>(null));
        gateway.CreateCustomerAsync(UserKey, Email, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new CustomerResponse { Customer = new Customer { Id = customerId } }));
        gateway.CreateSubscriptionAsync("eshop-pro", "pp", customerId, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Subscription(customerId, subscriptionId)));
        gateway.ReadSubscriptionAsync(subscriptionId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Subscription(customerId, subscriptionId)));
        gateway.FindSubscriptionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<SubscriptionResponse?>(null));
        return gateway;
    }

    private static SubscriptionResponse Subscription(int customerId, int id) => new()
    {
        Subscription = new MaxioAdvancedBilling.Models.Subscription
        {
            Id = id,
            State = SubscriptionState.Active,
            ProductPriceInCents = 29900,
            Product = new Product { Handle = "eshop-pro", Name = "Pro Plan" },
            CurrentPeriodEndsAt = DateTimeOffset.Parse("2027-01-21T00:00:00Z")
        }
    };

    [Fact]
    public async Task Subscribe_Twice_PostsOnceAndReplaysTheConfirmedClaim()
    {
        using var context = NewContext();
        var gateway = CatalogGateway();
        var service = Service(gateway, context);

        var first = await service.SubscribeAsync(UserKey, Email, null, CancellationToken.None);
        var second = await service.SubscribeAsync(UserKey, Email, null, CancellationToken.None);

        Assert.Equal(11, first.Id);
        Assert.Equal(first.Id, second.Id);
        await gateway.Received(1).CreateSubscriptionAsync(
            "eshop-pro", "pp", 7, Arg.Any<string>(), Arg.Any<CancellationToken>());
        Assert.Single(context.MaxioSubscriptionClaims);
        Assert.Equal(SubscriptionClaimStatus.Confirmed,
            context.MaxioSubscriptionClaims.Single().Status);
    }

    [Fact]
    public async Task Subscribe_UnknownCreateOutcome_ReconcilesByReference()
    {
        using var context = NewContext();
        var gateway = Substitute.For<IMaxioGateway>();
        gateway.ListProductFamiliesAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<ProductFamilyResponse>>(
                new[] { new ProductFamilyResponse { ProductFamily = new ProductFamily { Handle = "eshop-subscribe" } } }));
        gateway.ListProductsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<(IReadOnlyList<ProductResponse> Items, bool Truncated)>(
                (new[] { new ProductResponse { Product = new Product
                {
                    Handle = "eshop-pro", Name = "Pro Plan", PriceInCents = 29900,
                    ProductPricePointHandle = "pp"
                } } }, false)));
        gateway.ListPricePointsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<(IReadOnlyList<ProductPricePoint> Items, bool Truncated)>(
                (new[] { new ProductPricePoint
                {
                    Handle = "pp", PriceInCents = 29900, Type = PricePointType.Default
                } }, false)));
        gateway.FindCustomerAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<CustomerResponse?>(new CustomerResponse { Customer = new Customer { Id = 7 } }));
        gateway.CreateSubscriptionAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<SubscriptionResponse>>(_ =>
                Task.FromException<SubscriptionResponse>(new MaxioServiceException("connection lost", outcomeUnknown: true)));
        gateway.FindSubscriptionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<SubscriptionResponse?>(Subscription(7, 99)));

        var result = await Service(gateway, context).SubscribeAsync(UserKey, Email, "eshop-pro", CancellationToken.None);

        Assert.Equal(99, result.Id);
        Assert.Equal(SubscriptionClaimStatus.Confirmed, context.MaxioSubscriptionClaims.Single().Status);
    }

    [Fact]
    public async Task Subscribe_UnknownPlan_IsRejectedBeforeAnyClaimOrProviderWrite()
    {
        using var context = NewContext();
        var gateway = CatalogGateway();
        var service = Service(gateway, context);

        var ex = await Assert.ThrowsAsync<MaxioServiceException>(() =>
            service.SubscribeAsync(UserKey, Email, "not-a-plan", CancellationToken.None));

        Assert.True(ex.CallerError);
        Assert.Empty(context.MaxioSubscriptionClaims);
        await gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default!, default!, default, default!, default);
    }

    [Fact]
    public async Task Subscribe_ConcurrentPendingClaim_IsRejectedWithoutDuplicateProviderWrite()
    {
        using var context = NewContext();
        context.MaxioSubscriptionClaims.Add(new MaxioSubscriptionClaim(
            UserKey + "\u001f" + "eshop-pro", UserKey, "eshop-pro", DateTimeOffset.UtcNow));
        await context.SaveChangesAsync();
        var gateway = CatalogGateway();

        var ex = await Assert.ThrowsAsync<MaxioServiceException>(() =>
            Service(gateway, context).SubscribeAsync(UserKey, Email, "eshop-pro", CancellationToken.None));

        Assert.Equal(System.Net.HttpStatusCode.Conflict, ex.StatusCode);
        await gateway.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default!, default!, default, default!, default);
    }
}
