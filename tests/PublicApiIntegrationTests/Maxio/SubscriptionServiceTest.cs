using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.Infrastructure.Maxio.WireModels;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Maxio;

[TestClass]
public class SubscriptionServiceTest
{
    private sealed class FakeClient : IMaxioClient
    {
        public List<Product> Products { get; } = new();
        public Dictionary<string, Customer> Customers { get; } = new();
        public Dictionary<string, Subscription> Subscriptions { get; } = new();
        public int CustomerCreates { get; private set; }
        public int SubscriptionCreates { get; private set; }

        public Task<Customer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken) =>
            Task.FromResult(Customers.TryGetValue(reference, out var customer) ? customer : null);

        public Task<Customer> CreateCustomerAsync(CreateCustomerBody customer, CancellationToken cancellationToken)
        {
            CustomerCreates++;
            var created = new Customer { Id = 100 + Customers.Count, Reference = customer.Reference, Email = customer.Email };
            Customers[customer.Reference] = created;
            return Task.FromResult(created);
        }

        public Task<IReadOnlyList<Product>> ListProductsForFamilyAsync(string familyHandle, CancellationToken cancellationToken) =>
            Task.FromResult((IReadOnlyList<Product>)Products);

        public Task<Subscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken) =>
            Task.FromResult(Subscriptions.TryGetValue(reference, out var subscription) ? subscription : null);

        public Task<Subscription> CreateSubscriptionAsync(CreateSubscriptionBody subscription, CancellationToken cancellationToken)
        {
            SubscriptionCreates++;
            var created = new Subscription
            {
                Id = 900 + Subscriptions.Count,
                State = "active",
                Reference = subscription.Reference,
                Currency = "USD",
                ProductPriceInCents = Products.First(p => p.Handle == subscription.ProductHandle).PriceInCents,
                Customer = Customers.Values.Single(c => c.Id == subscription.CustomerId),
                Product = Products.First(p => p.Handle == subscription.ProductHandle),
                CurrentPeriodEndsAt = "2027-01-21T00:00:00+00:00",
                CreatedAt = "2026-12-21T00:00:00+00:00"
            };
            Subscriptions[subscription.Reference] = created;
            return Task.FromResult(created);
        }

        public Task<IReadOnlyList<Subscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken) =>
            Task.FromResult((IReadOnlyList<Subscription>)Subscriptions.Values.Where(s => s.Customer?.Id == customerId).ToList());
    }

    private static SubscriptionService CreateService(FakeClient client) => new(
        client,
        Options.Create(new MaxioSettings { ProductFamilyHandle = "family", ApiKey = "test-key", Subdomain = "site" }),
        NullLogger<SubscriptionService>.Instance);

    private static FakeClient SeededClient()
    {
        var client = new FakeClient();
        client.Products.Add(new Product
        {
            Id = 1,
            Handle = "pro",
            Name = "Pro Plan",
            PriceInCents = 29900,
            Interval = 1,
            IntervalUnit = "month",
            DefaultProductPricePointId = 11
        });
        return client;
    }

    [TestMethod]
    public async Task PlansAreMappedFromMaxioCatalog()
    {
        var service = CreateService(SeededClient());

        var plans = await service.ListPlansAsync();

        Assert.AreEqual(1, plans.Count);
        Assert.AreEqual("pro", plans[0].Handle);
        Assert.AreEqual(29900, plans[0].PriceInCents);
        Assert.AreEqual("1 month", plans[0].BillingInterval);
    }

    [TestMethod]
    public async Task RepeatedSubscribeReusesCustomerAndSubscription()
    {
        var client = SeededClient();
        var service = CreateService(client);

        var first = await service.SubscribeAsync("user-1", "user@example.com", "pro");
        var second = await service.SubscribeAsync("user-1", "user@example.com", "pro");

        Assert.IsTrue(first.Created);
        Assert.IsFalse(second.Created);
        Assert.AreEqual(first.Subscription.Id, second.Subscription.Id);
        Assert.AreEqual("active", second.Subscription.State);
        Assert.AreEqual(29900, second.Subscription.PriceInCents);
        Assert.AreEqual("eshop-user:user-1:pro", second.Subscription.Reference);
        Assert.AreEqual(1, client.CustomerCreates);
        Assert.AreEqual(1, client.SubscriptionCreates);
    }

    [TestMethod]
    public async Task DifferentPlansGetDifferentSubscriptionsForSameUser()
    {
        var client = SeededClient();
        client.Products.Add(new Product { Id = 2, Handle = "basic", Name = "Basic", PriceInCents = 2900, Interval = 1, IntervalUnit = "month" });
        var service = CreateService(client);

        await service.SubscribeAsync("user-1", "user@example.com", "pro");
        await service.SubscribeAsync("user-1", "user@example.com", "basic");

        Assert.AreEqual(1, client.CustomerCreates);
        Assert.AreEqual(2, client.SubscriptionCreates);
        var subscriptions = await service.ListSubscriptionsAsync("user-1");
        Assert.AreEqual(2, subscriptions.Count);
    }

    [TestMethod]
    public async Task DefaultPlanIsTheFlagshipEnrollablePlan()
    {
        var client = SeededClient();
        client.Products.Add(new Product { Id = 2, Handle = "basic", Name = "Basic", PriceInCents = 2900, Interval = 1, IntervalUnit = "month" });
        client.Products.Add(new Product
        {
            Id = 3, Handle = "card-only", Name = "Card only", PriceInCents = 99900,
            Interval = 1, IntervalUnit = "month", RequireCreditCard = true
        });
        var service = CreateService(client);

        var result = await service.SubscribeAsync("user-1", "user@example.com", null);

        Assert.AreEqual("pro", result.Subscription.PlanHandle);
    }

    [TestMethod]
    public async Task UnknownPlanIsRejectedWithoutWrites()
    {
        var client = SeededClient();
        var service = CreateService(client);

        await Assert.ThrowsExceptionAsync<KeyNotFoundException>(async () =>
            await service.SubscribeAsync("user-1", "user@example.com", "does-not-exist"));
        Assert.AreEqual(0, client.CustomerCreates);
        Assert.AreEqual(0, client.SubscriptionCreates);
    }

    [TestMethod]
    public async Task UnknownUserHasNoSubscriptions()
    {
        var service = CreateService(SeededClient());

        var subscriptions = await service.ListSubscriptionsAsync("nobody");

        Assert.AreEqual(0, subscriptions.Count);
    }
}
