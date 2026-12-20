using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class SubscriptionServiceTests
{
    private static readonly ClaimsPrincipal Shopper = new(
        new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "demouser@microsoft.com") }, "test"));

    private static SubscriptionService CreateService(FakeMaxioClient maxio) => new(
        maxio,
        new FakeShopperResolver(),
        Options.Create(new MaxioOptions
        {
            ApiKey = "unit-test-key",
            Subdomain = "unit-test-site",
            ProductFamilyHandle = "unit-test-family"
        }),
        NullLogger<SubscriptionService>.Instance);

    [TestMethod]
    public async Task Subscribe_CreatesCustomerAndReturnsReadBackState()
    {
        var maxio = new FakeMaxioClient
        {
            Products = new List<MaxioProduct> { ProPlan() },
            SubscriptionToCreate = Subscription("77", "pending", null),
            SubscriptionToRead = Subscription("77", "active", "2027-01-21T00:00:00Z")
        };
        var service = CreateService(maxio);

        var result = await service.SubscribeAsync(Shopper, "eshop-pro", CancellationToken.None);

        Assert.IsTrue(result.Created);
        Assert.AreEqual("active", result.Subscription.State);
        Assert.AreEqual("299.00", result.Subscription.Price);
        Assert.AreEqual("eshop-pro", result.Subscription.PlanHandle);
        Assert.AreEqual(DateTimeOffset.Parse("2027-01-21T00:00:00Z"), result.Subscription.NextBillingDate);
        Assert.AreEqual(1, maxio.CustomerCreates);
        Assert.AreEqual(1, maxio.SubscriptionCreates);
        Assert.AreEqual("remittance", maxio.LastCollectionMethod);
        Assert.IsFalse(string.IsNullOrWhiteSpace(maxio.LastUniquenessToken));
    }

    [TestMethod]
    public async Task Subscribe_TwiceReturnsExistingSubscriptionWithoutCreatingAnother()
    {
        var existing = Subscription("88", "active", "2027-02-01T00:00:00Z");
        var maxio = new FakeMaxioClient
        {
            Products = new List<MaxioProduct> { ProPlan() },
            Customer = Customer(),
            CustomerSubscriptions = new List<MaxioSubscription> { existing }
        };
        var service = CreateService(maxio);

        var result = await service.SubscribeAsync(Shopper, "eshop-pro", CancellationToken.None);

        Assert.IsFalse(result.Created);
        Assert.AreEqual("88", result.Subscription.Id);
        Assert.AreEqual(0, maxio.CustomerCreates);
        Assert.AreEqual(0, maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task Subscribe_OnDuplicateResponseReconcilesByReference()
    {
        var reconciled = Subscription("99", "active", "2027-03-01T00:00:00Z");
        var maxio = new FakeMaxioClient
        {
            Products = new List<MaxioProduct> { ProPlan() },
            Customer = Customer(),
            ThrowDuplicateOnCreate = true,
            SubscriptionByReference = reconciled
        };
        var service = CreateService(maxio);

        var result = await service.SubscribeAsync(Shopper, "eshop-pro", CancellationToken.None);

        Assert.IsFalse(result.Created);
        Assert.AreEqual("99", result.Subscription.Id);
        Assert.AreEqual(1, maxio.SubscriptionCreates, "a 409 must not be blindly retried");
        Assert.AreEqual(1, maxio.LookupsByReference);
    }

    [TestMethod]
    public async Task Subscribe_ToDifferentPlanWhileActive_IsRejected()
    {
        var maxio = new FakeMaxioClient
        {
            Products = new List<MaxioProduct> { ProPlan(), new MaxioProduct { Handle = "basic-plan", Name = "Basic Plan" } },
            Customer = Customer(),
            CustomerSubscriptions = new List<MaxioSubscription> { Subscription("88", "active", null) }
        };
        var service = CreateService(maxio);

        await Assert.ThrowsExceptionAsync<SubscriptionConflictException>(
            () => service.SubscribeAsync(Shopper, "basic-plan", CancellationToken.None));
        Assert.AreEqual(0, maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task ListPlans_ExcludesArchivedProducts()
    {
        var maxio = new FakeMaxioClient
        {
            Products = new List<MaxioProduct>
            {
                ProPlan(),
                new MaxioProduct { Handle = "old-plan", Name = "Old Plan", ArchivedAt = "2026-01-01T00:00:00Z" }
            }
        };
        var service = CreateService(maxio);

        var plans = await service.ListPlansAsync(CancellationToken.None);

        Assert.AreEqual(1, plans.Count);
        Assert.AreEqual("eshop-pro", plans[0].Handle);
    }

    [TestMethod]
    public async Task ListMySubscriptions_ReturnsEmptyWhenNoMaxioCustomerExists()
    {
        var service = CreateService(new FakeMaxioClient());

        var subscriptions = await service.ListMySubscriptionsAsync(Shopper, CancellationToken.None);

        Assert.AreEqual(0, subscriptions.Count);
    }

    [TestMethod]
    public void MaxioOptions_UsesBaseUrlOverrideVerbatim()
    {
        var options = new MaxioOptions
        {
            ApiKey = "unit-test-key",
            ProductFamilyHandle = "unit-test-family",
            BaseUrl = "https://gateway.example.test/api/v1/billing"
        };

        Assert.AreEqual("https://gateway.example.test/api/v1/billing/", options.GetBaseAddress());

        options.BaseUrl = null;
        options.Subdomain = "unit-test-site";
        Assert.AreEqual("https://unit-test-site.chargify.com/", options.GetBaseAddress());
    }

    private static MaxioProduct ProPlan() => new()
    {
        Id = "7126957",
        Handle = "eshop-pro",
        Name = "Pro Plan",
        PriceInCents = 29900,
        Interval = 1,
        IntervalUnit = "month"
    };

    private static MaxioCustomer Customer() => new()
    {
        Id = "100000001",
        Reference = "eshoponweb:user:unit-test",
        Email = "demouser@microsoft.com"
    };

    private static MaxioSubscription Subscription(string id, string state, string? nextBillingAt) => new()
    {
        Id = id,
        State = state,
        Product = ProPlan(),
        Customer = Customer(),
        ProductPriceInCents = 29900,
        CurrentPeriodEndsAt = nextBillingAt,
        CreatedAt = "2026-12-21T00:00:00Z"
    };

    private sealed class FakeShopperResolver : IShopperResolver
    {
        public Task<ShopperIdentity> ResolveAsync(ClaimsPrincipal principal, CancellationToken cancellationToken) =>
            Task.FromResult(new ShopperIdentity("unit-test-user", "demouser@microsoft.com"));
    }

    private sealed class FakeMaxioClient : IMaxioClient
    {
        public List<MaxioProduct> Products { get; set; } = new();
        public MaxioCustomer? Customer { get; set; }
        public List<MaxioSubscription> CustomerSubscriptions { get; set; } = new();
        public MaxioSubscription? SubscriptionToCreate { get; set; }
        public MaxioSubscription? SubscriptionToRead { get; set; }
        public MaxioSubscription? SubscriptionByReference { get; set; }
        public bool ThrowDuplicateOnCreate { get; set; }
        public int CustomerCreates { get; private set; }
        public int SubscriptionCreates { get; private set; }
        public int LookupsByReference { get; private set; }
        public string? LastCollectionMethod { get; private set; }
        public string? LastUniquenessToken { get; private set; }

        public Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(string handle, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<MaxioProduct>>(Products);

        public Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken ct) =>
            Task.FromResult(Customer);

        public Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerCreate customer, string uniquenessToken, CancellationToken ct)
        {
            CustomerCreates++;
            Customer = new MaxioCustomer { Id = "100000001", Reference = customer.Reference, Email = customer.Email };
            return Task.FromResult(Customer);
        }

        public Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(string customerId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<MaxioSubscription>>(CustomerSubscriptions);

        public Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken ct)
        {
            LookupsByReference++;
            return Task.FromResult(SubscriptionByReference);
        }

        public Task<MaxioSubscription> CreateSubscriptionAsync(
            string planHandle, string customerId, string reference, string paymentCollectionMethod,
            string uniquenessToken, CancellationToken ct)
        {
            SubscriptionCreates++;
            LastCollectionMethod = paymentCollectionMethod;
            LastUniquenessToken = uniquenessToken;

            if (ThrowDuplicateOnCreate)
            {
                throw new MaxioApiException(HttpStatusCode.Conflict, "subscriptions.json", new[] { "DuplicateSubmissionError" });
            }

            return Task.FromResult(SubscriptionToCreate ?? throw new InvalidOperationException("No subscription configured"));
        }

        public Task<MaxioSubscription?> GetSubscriptionAsync(string subscriptionId, CancellationToken ct) =>
            Task.FromResult(SubscriptionToRead);
    }
}
