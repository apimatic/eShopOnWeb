using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Exercises the idempotency and mapping logic without contacting Maxio. The fake reproduces
/// the reference-uniqueness behavior documented and observed on the sandbox site.
/// </summary>
[TestClass]
public class SubscriptionServiceTests
{
    private static SubscriptionIdentity Identity(string name = "demouser@example.com")
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.Name, name) }, "Bearer"));
        return SubscriptionIdentity.FromClaimsPrincipal(principal);
    }

    private static (SubscriptionService Service, FakeMaxioClient Client) CreateService(FakeMaxioClient? client = null)
    {
        client ??= new FakeMaxioClient();
        var service = new SubscriptionService(
            client,
            new MemoryCache(new MemoryCacheOptions()),
            Options.Create(new MaxioOptions { ProductFamilyHandle = "test-family" }),
            new SubscriptionMutationLocks(),
            NullLogger<SubscriptionService>.Instance);
        return (service, client);
    }

    [TestMethod]
    public async Task SubscribingTwiceReusesOneCustomerAndOneSubscription()
    {
        var (service, client) = CreateService();
        var identity = Identity();

        var first = await service.SubscribeAsync(identity, "pro-plan");
        var second = await service.SubscribeAsync(identity, "pro-plan");

        Assert.IsTrue(first.Created);
        Assert.IsFalse(second.Created);
        Assert.AreEqual(first.Subscription.Id, second.Subscription.Id);
        Assert.AreEqual(1, client.CustomerCreateCalls);
        Assert.AreEqual(1, client.SubscriptionCreateCalls);
        Assert.AreEqual("pro-plan", second.Subscription.PlanHandle);
        Assert.AreEqual(299m, second.Subscription.Price);
        Assert.AreEqual("active", second.Subscription.State);
        Assert.IsNotNull(second.Subscription.NextBillingAt);
    }

    [TestMethod]
    public async Task ReferenceRaceOnCustomerCreationResolvesToExistingCustomer()
    {
        var (service, client) = CreateService();
        var identity = Identity();
        client.HideCustomerOnFirstLookup = true;
        client.ThrowConflictOnFirstCustomerCreate = true;

        var result = await service.SubscribeAsync(identity, "pro-plan");

        Assert.AreEqual(1, client.CustomerCreateCalls);
        Assert.AreEqual(1, client.SubscriptionCreateCalls);
        Assert.IsTrue(result.Created);
    }

    [TestMethod]
    public async Task ReferenceRaceOnSubscriptionCreationResolvesToExistingSubscription()
    {
        var (service, client) = CreateService();
        var identity = Identity();
        var reference = identity.SubscriptionReferenceFor("pro-plan");
        var customer = new MaxioCustomer(42, identity.Email, identity.CustomerReference);
        client.Customers[identity.CustomerReference] = customer;
        client.Subscriptions[reference] = MaxioFacts.Subscription(77, reference, customer.Id);
        client.HideSubscriptionOnFirstLookup = true;
        client.ThrowConflictOnFirstSubscriptionCreate = true;

        var result = await service.SubscribeAsync(identity, "pro-plan");

        Assert.IsFalse(result.Created);
        Assert.AreEqual(77, result.Subscription.Id);
        Assert.AreEqual(1, client.SubscriptionCreateCalls);
    }

    [TestMethod]
    public async Task PlansExcludeArchivedProductsAndUnknownPlansAreRejected()
    {
        var (service, client) = CreateService();
        client.Products.Add(MaxioFacts.Product("archived-plan", archived: true));
        client.Products.Add(MaxioFacts.Product("visible-plan"));

        var plans = await service.GetPlansAsync();

        Assert.IsFalse(plans.Any(p => p.Handle == "archived-plan"));
        Assert.IsTrue(plans.Any(p => p.Handle == "visible-plan"));
        await Assert.ThrowsExceptionAsync<InvalidPlanException>(() => service.SubscribeAsync(Identity(), "archived-plan"));
    }

    [TestMethod]
    public async Task MySubscriptionsIsEmptyForNewShopperAndListsOwnedSubscriptionsAfterwards()
    {
        var (service, _) = CreateService();
        var identity = Identity();

        Assert.AreEqual(0, (await service.GetMySubscriptionsAsync(identity)).Count);

        await service.SubscribeAsync(identity, "pro-plan");
        var mine = await service.GetMySubscriptionsAsync(identity);

        Assert.AreEqual(1, mine.Count);
        Assert.AreEqual("pro-plan", mine[0].PlanHandle);
        Assert.AreEqual(29900, mine[0].PriceInCents);
        Assert.AreEqual("active", mine[0].State);
    }

    [TestMethod]
    public void IdentityProducesStableOpaqueReferences()
    {
        var first = Identity();
        var second = Identity();
        var other = Identity("someone-else@example.com");

        Assert.AreEqual(first.CustomerReference, second.CustomerReference);
        Assert.AreNotEqual(first.CustomerReference, other.CustomerReference);
        Assert.AreEqual(first.SubscriptionReferenceFor("pro-plan"), second.SubscriptionReferenceFor("pro-plan"));
        Assert.AreNotEqual(first.SubscriptionReferenceFor("pro-plan"), first.SubscriptionReferenceFor("basic-plan"));
        Assert.IsFalse(first.CustomerReference.Contains("demouser", StringComparison.OrdinalIgnoreCase));
    }

    private sealed class FakeMaxioClient : IMaxioBillingClient
    {
        public List<MaxioCatalogProduct> Products { get; } = new()
        {
            MaxioFacts.Product("pro-plan"),
            MaxioFacts.Product("basic-plan", priceInCents: 2900)
        };

        public ConcurrentDictionary<string, MaxioCustomer> Customers { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, MaxioBillingSubscription> Subscriptions { get; } = new(StringComparer.Ordinal);
        public int CustomerCreateCalls;
        public int SubscriptionCreateCalls;
        public bool HideCustomerOnFirstLookup;
        public bool HideSubscriptionOnFirstLookup;
        public bool ThrowConflictOnFirstCustomerCreate;
        public bool ThrowConflictOnFirstSubscriptionCreate;

        public Task<IReadOnlyList<MaxioCatalogProduct>> ListFamilyProductsAsync(string familyHandle, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MaxioCatalogProduct>>(Products);

        public Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
        {
            if (HideCustomerOnFirstLookup)
            {
                HideCustomerOnFirstLookup = false;
                return Task.FromResult<MaxioCustomer?>(null);
            }

            return Task.FromResult(Customers.TryGetValue(reference, out var customer) ? customer : null);
        }

        public Task<MaxioCustomer> CreateCustomerAsync(string firstName, string lastName, string email, string reference, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref CustomerCreateCalls);
            if (ThrowConflictOnFirstCustomerCreate)
            {
                // Simulate another API instance having created the same customer just first.
                ThrowConflictOnFirstCustomerCreate = false;
                Customers.TryAdd(reference, new MaxioCustomer(Customers.Count + 100, email, reference));
                return Task.FromException<MaxioCustomer>(ReferenceConflict("customers.json"));
            }

            var customer = new MaxioCustomer(Customers.Count + 100, email, reference);
            if (!Customers.TryAdd(reference, customer))
            {
                return Task.FromException<MaxioCustomer>(ReferenceConflict("customers.json"));
            }

            return Task.FromResult(customer);
        }

        public Task<MaxioBillingSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken = default)
        {
            if (HideSubscriptionOnFirstLookup)
            {
                HideSubscriptionOnFirstLookup = false;
                return Task.FromResult<MaxioBillingSubscription?>(null);
            }

            return Task.FromResult(Subscriptions.TryGetValue(reference, out var subscription) ? subscription : null);
        }

        public Task<MaxioBillingSubscription> CreateSubscriptionAsync(int customerId, string productHandle, string reference, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref SubscriptionCreateCalls);
            if (ThrowConflictOnFirstSubscriptionCreate)
            {
                ThrowConflictOnFirstSubscriptionCreate = false;
                return Task.FromException<MaxioBillingSubscription>(ReferenceConflict("subscriptions.json"));
            }

            var subscription = MaxioFacts.Subscription(Subscriptions.Count + 1000, reference, customerId, productHandle);
            if (!Subscriptions.TryAdd(reference, subscription))
            {
                return Task.FromException<MaxioBillingSubscription>(ReferenceConflict("subscriptions.json"));
            }

            return Task.FromResult(subscription);
        }

        public Task<IReadOnlyList<MaxioBillingSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<MaxioBillingSubscription>>(
                Subscriptions.Values.Where(s => s.CustomerId == customerId).ToList());

        private static MaxioApiException ReferenceConflict(string path) =>
            new(HttpStatusCode.UnprocessableEntity, new[] { "Reference: must be unique - that value has been taken." }, path);
    }

    private static class MaxioFacts
    {
        public static MaxioCatalogProduct Product(string handle, int priceInCents = 29900, bool archived = false) =>
            new(1, handle, handle, $"Plan {handle}", priceInCents, 1, "month", null, null, null,
                false, "test-family", archived ? DateTimeOffset.UtcNow : null);

        public static MaxioBillingSubscription Subscription(int id, string reference, int customerId, string planHandle = "pro-plan") =>
            new(id, "active", reference, 29900, DateTimeOffset.UtcNow.AddMonths(1), DateTimeOffset.UtcNow.AddMonths(1),
                DateTimeOffset.UtcNow, null, DateTimeOffset.UtcNow, planHandle, planHandle, 1, "month", customerId);
    }
}
