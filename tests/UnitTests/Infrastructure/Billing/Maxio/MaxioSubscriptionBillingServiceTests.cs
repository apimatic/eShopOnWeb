using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing.Maxio;

public class MaxioSubscriptionBillingServiceTests
{
    [Fact]
    public async Task SubscribeAsync_IsIdempotentForSameUserAndPlan()
    {
        var apiClient = new FakeMaxioApiClient();
        var service = CreateService(apiClient);

        var first = await service.SubscribeAsync("User@Example.com", "User@Example.com", "test-pro");
        var second = await service.SubscribeAsync("User@Example.com", "User@Example.com", "test-pro");

        Assert.False(first.AlreadyExisted);
        Assert.True(second.AlreadyExisted);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Equal(1, apiClient.CreateCustomerCalls);
        Assert.Equal(1, apiClient.CreateSubscriptionCalls);
    }

    [Fact]
    public async Task GetAvailablePlansAsync_ReturnsNonArchivedPlansWithPrices()
    {
        var apiClient = new FakeMaxioApiClient();
        apiClient.Products.Add(new MaxioProduct(
            3, "Old Plan", "old-plan", null, 100, 1, "month", 11, "old", 11, false, true, false, DateTimeOffset.UtcNow));
        var service = CreateService(apiClient);

        var plans = await service.GetAvailablePlansAsync();

        var plan = Assert.Single(plans);
        Assert.Equal("test-pro", plan.Handle);
        Assert.Equal(299m, plan.Price);
        Assert.Equal(29900, plan.PriceInCents);
    }

    private static ISubscriptionBillingService CreateService(IMaxioApiClient apiClient)
    {
        var options = Options.Create(new MaxioOptions
        {
            ApiKey = "test-key",
            Subdomain = "test-site",
            ProductFamilyHandle = "test-family"
        });

        var cache = new MemoryCache(new MemoryCacheOptions());
        return new MaxioSubscriptionBillingService(
            apiClient,
            options,
            cache,
            NullLogger<MaxioSubscriptionBillingService>.Instance);
    }

    private sealed class FakeMaxioApiClient : IMaxioApiClient
    {
        private readonly Dictionary<string, MaxioCustomer> _customers = new();
        private readonly Dictionary<long, List<MaxioSubscription>> _subscriptions = new();

        public int CreateCustomerCalls { get; private set; }
        public int CreateSubscriptionCalls { get; private set; }

        public List<MaxioProductFamily> Families { get; } = new()
        {
            new MaxioProductFamily(1, "eShop Subscribe", "test-family", null)
        };

        public List<MaxioProduct> Products { get; } = new()
        {
            new MaxioProduct(
                2, "Pro Plan", "test-pro", null, 29900, 1, "month",
                10, "price-point", 10, false, true, false, null)
        };

        public Task<IReadOnlyList<MaxioProductFamily>> GetProductFamiliesAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<MaxioProductFamily>>(Families);
        }

        public Task<IReadOnlyList<MaxioProduct>> GetProductsAsync(long productFamilyId, CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<MaxioProduct>>(Products);
        }

        public Task<MaxioCustomer?> LookupCustomerAsync(string reference, CancellationToken cancellationToken = default)
        {
            _customers.TryGetValue(reference, out var customer);
            return Task.FromResult(customer);
        }

        public Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerCreateRequest request, CancellationToken cancellationToken = default)
        {
            CreateCustomerCalls++;
            var customer = new MaxioCustomer(100 + CreateCustomerCalls, request.FirstName, request.LastName, request.Email, request.Reference);
            _customers[request.Reference] = customer;
            _subscriptions[customer.Id] = new List<MaxioSubscription>();
            return Task.FromResult(customer);
        }

        public Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
        {
            var subscriptions = _subscriptions.TryGetValue(customerId, out var list)
                ? list.ToList()
                : new List<MaxioSubscription>();
            return Task.FromResult<IReadOnlyList<MaxioSubscription>>(subscriptions);
        }

        public Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionCreateRequest request, CancellationToken cancellationToken = default)
        {
            CreateSubscriptionCalls++;
            var product = Products.Single(candidate => candidate.Handle == request.ProductHandle);
            var customer = _customers.Values.Single(candidate => candidate.Id == request.CustomerId);
            var now = DateTimeOffset.UtcNow;
            var subscription = new MaxioSubscription(
                500 + CreateSubscriptionCalls,
                "active",
                now.AddMonths(1),
                now.AddMonths(1),
                now,
                now,
                now,
                null,
                product.PriceInCents,
                request.PaymentCollectionMethod,
                product,
                customer);

            _subscriptions[customer.Id].Add(subscription);
            return Task.FromResult(subscription);
        }
    }
}
