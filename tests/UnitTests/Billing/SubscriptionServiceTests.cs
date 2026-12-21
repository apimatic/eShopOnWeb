using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Billing;

public class SubscriptionServiceTests
{
    private static readonly SubscriptionIdentity Shopper =
        new("user-1", "shopper@example.com", "shopper");

    [Fact]
    public async Task Subscribe_IsIdempotent_AcrossRepeatedCalls()
    {
        var client = new FakeMaxioClient();
        var service = CreateService(client);

        var first = await service.SubscribeAsync(Shopper, "eshop-pro", CancellationToken.None);
        var second = await service.SubscribeAsync(Shopper, "eshop-pro", CancellationToken.None);

        Assert.True(first.Created);
        Assert.False(second.Created);
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(1, client.CustomerCreates);
        Assert.Equal(1, client.SubscriptionCreates);
        Assert.Equal("remittance", client.LastCollectionMethod);
        Assert.Equal("active", second.State);
        Assert.Equal(29900, second.PriceInCents);
        Assert.NotNull(second.NextBillingDate);
    }

    [Fact]
    public async Task Subscribe_UsesDeterministicReferences()
    {
        var client = new FakeMaxioClient();
        var service = CreateService(client);

        await service.SubscribeAsync(Shopper, "eshop-pro", CancellationToken.None);

        Assert.Equal(MaxioReferenceBuilder.Customer(Shopper.UserKey), client.LastCustomerReference);
        Assert.Equal(MaxioReferenceBuilder.Subscription(Shopper.UserKey, "eshop-pro"), client.LastSubscriptionReference);
    }

    [Fact]
    public async Task Subscribe_RejectsPlanOutsideConfiguredFamily()
    {
        var service = CreateService(new FakeMaxioClient());

        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() =>
            service.SubscribeAsync(Shopper, "unknown-plan", CancellationToken.None));
    }

    [Fact]
    public async Task MySubscriptions_IsEmptyUntilMaxioCustomerExists()
    {
        var client = new FakeMaxioClient();
        var service = CreateService(client);

        Assert.Empty(await service.GetSubscriptionsAsync(Shopper, CancellationToken.None));

        await service.SubscribeAsync(Shopper, "eshop-pro", CancellationToken.None);
        var mine = await service.GetSubscriptionsAsync(Shopper, CancellationToken.None);

        Assert.Single(mine);
        Assert.Equal("eshop-pro", mine[0].PlanHandle);
    }

    private static SubscriptionService CreateService(IMaxioClient client) => new(
        client,
        new MemoryCache(new MemoryCacheOptions()),
        Options.Create(new MaxioOptions { ProductFamilyHandle = "eshop-subscribe" }),
        NullLogger<SubscriptionService>.Instance);

    private sealed class FakeMaxioClient : IMaxioClient
    {
        public int CustomerCreates { get; private set; }
        public int SubscriptionCreates { get; private set; }
        public string? LastCustomerReference { get; private set; }
        public string? LastSubscriptionReference { get; private set; }
        public string? LastCollectionMethod { get; private set; }

        private MaxioCustomer? Customer { get; set; }
        private MaxioSubscription? Subscription { get; set; }

        public Task<MaxioSite> ReadSiteAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new MaxioSite { RelationshipInvoicingEnabled = true });

        public Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken) =>
            Task.FromResult(Customer);

        public Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomerAttributes attributes, CancellationToken cancellationToken)
        {
            CustomerCreates++;
            LastCustomerReference = attributes.Reference;
            Customer = new MaxioCustomer { Id = 42, Reference = attributes.Reference, Email = attributes.Email };
            return Task.FromResult(Customer);
        }

        public Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken) =>
            Task.FromResult(Subscription);

        public Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscriptionAttributes attributes, CancellationToken cancellationToken)
        {
            SubscriptionCreates++;
            LastSubscriptionReference = attributes.Reference;
            LastCollectionMethod = attributes.PaymentCollectionMethod;
            Subscription = new MaxioSubscription
            {
                Id = 77,
                State = "active",
                Reference = attributes.Reference,
                ProductPriceInCents = 29900,
                CurrentPeriodEndsAt = new DateTimeOffset(2027, 1, 21, 0, 0, 0, TimeSpan.Zero),
                Product = new MaxioProduct { Handle = attributes.ProductHandle, Name = "Pro Plan" },
                Customer = Customer
            };
            return Task.FromResult(Subscription);
        }

        public Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MaxioSubscription>>(Subscription is null
                ? Array.Empty<MaxioSubscription>()
                : new[] { Subscription });

        public Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MaxioProduct>>(new[]
            {
                new MaxioProduct
                {
                    Handle = "eshop-pro",
                    Name = "Pro Plan",
                    PriceInCents = 29900,
                    Interval = 1,
                    IntervalUnit = "month",
                    ProductFamily = new MaxioProductFamily { Handle = "eshop-subscribe" }
                }
            });

        public Task<IReadOnlyList<MaxioPricePoint>> ListProductPricePointsAsync(string productHandle, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MaxioPricePoint>>(new[]
            {
                new MaxioPricePoint { Id = 5, Name = "Default", PriceInCents = 29900, Type = "default" }
            });
    }
}
