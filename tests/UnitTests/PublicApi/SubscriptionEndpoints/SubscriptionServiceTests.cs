using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.PublicApi.SubscriptionEndpoints;

public class SubscriptionServiceTests
{
    [Fact]
    public async Task GetPlansExcludesArchivedProducts()
    {
        var client = new FakeMaxioClient();
        client.Products.Add(new MaxioProduct { Id = 1, Name = "Pro Plan", Handle = "pro-plan", PriceInCents = 29900, Interval = 1, IntervalUnit = "month" });
        client.Products.Add(new MaxioProduct { Id = 2, Name = "Old Plan", Handle = "old-plan", PriceInCents = 100, ArchivedAt = DateTimeOffset.UtcNow });
        var service = CreateService(client);

        var plans = await service.GetPlansAsync();

        var plan = Assert.Single(plans);
        Assert.Equal("pro-plan", plan.Handle);
        Assert.Equal(299m, plan.Price);
    }

    [Fact]
    public async Task SubscribeCreatesRemittanceSubscriptionForNoCardPlan()
    {
        var client = new FakeMaxioClient();
        client.Products.Add(new MaxioProduct { Id = 1, Name = "Pro Plan", Handle = "pro-plan", PriceInCents = 29900, Interval = 1, IntervalUnit = "month", RequireCreditCard = false });
        client.Customers["eshop-user:alice@example.com"] = new MaxioCustomer { Id = 42, Reference = "eshop-user:alice@example.com" };
        var service = CreateService(client);

        var result = await service.SubscribeAsync("alice@example.com", "pro-plan");

        Assert.True(result.Created);
        Assert.Equal("pro-plan", result.Subscription.PlanHandle);
        Assert.Equal(29900, result.Subscription.PriceInCents);
        Assert.Equal("remittance", client.LastCreateSubscription!.PaymentCollectionMethod);
        Assert.Equal(42, client.LastCreateSubscription.CustomerId);
        Assert.Equal("eshop-sub:alice@example.com:pro-plan", client.LastCreateSubscription.Reference);
    }

    [Fact]
    public async Task SubscribeIsIdempotentForRepeatedCalls()
    {
        var client = new FakeMaxioClient();
        client.Products.Add(new MaxioProduct { Id = 1, Name = "Pro Plan", Handle = "pro-plan", PriceInCents = 29900, Interval = 1, IntervalUnit = "month" });
        client.Customers["eshop-user:alice@example.com"] = new MaxioCustomer { Id = 42, Reference = "eshop-user:alice@example.com" };
        var service = CreateService(client);

        var results = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(_ => service.SubscribeAsync("alice@example.com", "pro-plan")));

        Assert.Equal(1, client.CreateSubscriptionCalls);
        Assert.Single(results.Select(result => result.Subscription.Id).Distinct());
        Assert.Single(results.Where(result => result.Created));
    }

    [Fact]
    public async Task SubscribeThrowsForUnknownPlan()
    {
        var client = new FakeMaxioClient();
        client.Products.Add(new MaxioProduct { Id = 1, Name = "Pro Plan", Handle = "pro-plan", PriceInCents = 29900, Interval = 1, IntervalUnit = "month" });
        var service = CreateService(client);

        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() =>
            service.SubscribeAsync("alice@example.com", "missing-plan"));
    }

    [Fact]
    public async Task GetMySubscriptionsReturnsEmptyWhenCustomerDoesNotExist()
    {
        var service = CreateService(new FakeMaxioClient());

        var subscriptions = await service.GetMySubscriptionsAsync("nobody@example.com");

        Assert.Empty(subscriptions);
    }

    private static SubscriptionService CreateService(IMaxioClient client)
    {
        var options = Options.Create(new MaxioOptions
        {
            ApiKey = "test-api-key",
            Subdomain = "site",
            ProductFamilyHandle = "test-family"
        });

        return new SubscriptionService(
            client,
            options,
            null!,
            Substitute.For<ILogger<SubscriptionService>>());
    }

    private sealed class FakeMaxioClient : IMaxioClient
    {
        public List<MaxioProduct> Products { get; } = new();

        public Dictionary<string, MaxioCustomer> Customers { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, MaxioSubscription> Subscriptions { get; } = new(StringComparer.OrdinalIgnoreCase);

        public MaxioCreateSubscriptionInput? LastCreateSubscription { get; private set; }

        public int CreateSubscriptionCalls { get; private set; }

        public Task<IReadOnlyList<MaxioProduct>> ListProductsForFamilyAsync(string productFamilyHandle, CancellationToken cancellationToken = default)
        {
            return Task.FromResult<IReadOnlyList<MaxioProduct>>(Products.ToList());
        }

        public Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
        {
            Customers.TryGetValue(reference, out var customer);
            return Task.FromResult(customer);
        }

        public Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerInput customer, CancellationToken cancellationToken = default)
        {
            var created = new MaxioCustomer
            {
                Id = Customers.Count + 100,
                Reference = customer.Reference,
                Email = customer.Email,
                FirstName = customer.FirstName,
                LastName = customer.LastName
            };
            Customers[customer.Reference ?? string.Empty] = created;
            return Task.FromResult(created);
        }

        public Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
        {
            Subscriptions.TryGetValue(reference, out var subscription);
            return Task.FromResult(subscription);
        }

        public Task<MaxioSubscription> CreateSubscriptionAsync(MaxioCreateSubscriptionInput subscription, CancellationToken cancellationToken = default)
        {
            CreateSubscriptionCalls++;
            LastCreateSubscription = subscription;
            var product = Products.FirstOrDefault(candidate => candidate.Handle == subscription.ProductHandle);
            var created = new MaxioSubscription
            {
                Id = 500 + CreateSubscriptionCalls,
                State = "active",
                Reference = subscription.Reference,
                ProductPriceInCents = product?.PriceInCents ?? 0,
                CurrentPeriodEndsAt = DateTimeOffset.UtcNow.AddMonths(1),
                PaymentCollectionMethod = subscription.PaymentCollectionMethod ?? "automatic",
                Customer = new MaxioCustomer { Id = subscription.CustomerId },
                Product = product
            };
            Subscriptions[subscription.Reference ?? string.Empty] = created;
            return Task.FromResult(created);
        }

        public Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default)
        {
            var matches = Subscriptions.Values.Where(subscription => subscription.Customer?.Id == customerId).ToList();
            return Task.FromResult<IReadOnlyList<MaxioSubscription>>(matches);
        }
    }
}
