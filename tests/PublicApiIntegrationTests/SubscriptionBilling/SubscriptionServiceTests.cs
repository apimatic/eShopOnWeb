using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionBilling;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionBilling;

[TestClass]
public class SubscriptionServiceTests
{
    private static readonly ApplicationUser User = new()
    {
        Id = "user-1",
        Email = "shopper@example.com",
        UserName = "shopper@example.com"
    };

    private static SubscriptionService CreateService(FakeMaxioClient client) => new(
        client,
        new MemoryCache(new MemoryCacheOptions()),
        Options.Create(new MaxioSettings { ProductFamilyHandle = "test-family" }),
        NullLogger<SubscriptionService>.Instance);

    [TestMethod]
    public async Task CatalogFiltersUnusablePlansAndSelectsCardlessBillingMode()
    {
        var client = new FakeMaxioClient
        {
            Products = new List<MaxioProduct>
            {
                Product(1, "pro", 29900, false, null),
                Product(2, "basic", 2900, false, DateTimeOffset.UtcNow),
                Product(3, "card-only", 1000, true, null),
                Product(4, null, 500, false, null)
            },
            Site = new MaxioSite { Currency = "EUR", RelationshipInvoicingEnabled = true }
        };

        var catalog = await CreateService(client).GetCatalogAsync(CancellationToken.None);

        Assert.AreEqual("EUR", catalog.Currency);
        Assert.AreEqual(1, catalog.Plans.Count);
        Assert.AreEqual("pro", catalog.Plans[0].Handle);
        Assert.AreEqual(299m, catalog.Plans[0].Price);
        Assert.AreEqual("remittance", catalog.Plans[0].PaymentCollectionMethod);
    }

    [TestMethod]
    public async Task SubscribeReturnsExistingSubscriptionForRepeatedClick()
    {
        var existing = Subscription(11, "eshop-sub:user-1:pro", "active");
        var client = new FakeMaxioClient
        {
            Customer = new MaxioCustomer { Id = 42 },
            Subscriptions = new List<MaxioSubscription> { existing }
        };

        var result = await CreateService(client).SubscribeAsync(User, Plan("pro"), CancellationToken.None);

        Assert.IsTrue(result.AlreadySubscribed);
        Assert.AreEqual(11, result.Subscription.Id);
        Assert.AreEqual(0, client.CreateSubscriptionCalls);
        Assert.AreEqual(0, client.CreateCustomerCalls);
    }

    [TestMethod]
    public async Task SubscribeRecoversFromDuplicatePreventionConflict()
    {
        var created = Subscription(12, "eshop-sub:user-1:pro", "active");
        var client = new FakeMaxioClient
        {
            Customer = new MaxioCustomer { Id = 42 },
            SubscriptionByReference = created,
            OnCreateSubscription = _ => throw new MaxioApiException(
                HttpStatusCode.Conflict, "POST", "subscriptions.json", Array.Empty<string>(), "duplicate")
        };

        var result = await CreateService(client).SubscribeAsync(User, Plan("pro"), CancellationToken.None);

        Assert.IsTrue(result.AlreadySubscribed);
        Assert.AreEqual(12, result.Subscription.Id);
        Assert.AreEqual(1, client.CreateSubscriptionCalls);
    }

    [TestMethod]
    public async Task SubscribeCreatesOneCustomerAndSendsStableReferences()
    {
        CreateSubscriptionRequest? sent = null;
        CreateCustomerRequest? customerRequest = null;
        var client = new FakeMaxioClient
        {
            OnCreateCustomer = request =>
            {
                customerRequest = request;
                return new MaxioCustomer { Id = 99, Reference = request.Customer.Reference };
            },
            OnCreateSubscription = request =>
            {
                sent = request;
                return Subscription(13, request.Subscription.Reference, "active");
            }
        };

        var result = await CreateService(client).SubscribeAsync(User, Plan("pro"), CancellationToken.None);

        Assert.IsFalse(result.AlreadySubscribed);
        Assert.AreEqual("eshop-onweb:user-1", customerRequest!.Customer.Reference);
        Assert.AreEqual("shopper@example.com", customerRequest.Customer.Email);
        Assert.AreEqual("eshop-sub:user-1:pro", sent!.Subscription.Reference);
        Assert.AreEqual("pro", sent.Subscription.ProductHandle);
        Assert.AreEqual("remittance", sent.Subscription.PaymentCollectionMethod);
        Assert.IsTrue(Guid.TryParse(sent.UniquenessToken, out _));
        Assert.AreEqual(1, client.CreateCustomerCalls);
        Assert.AreEqual(1, client.CreateSubscriptionCalls);
    }

    [TestMethod]
    public async Task MySubscriptionsMapsPriceStateAndNextBillingDate()
    {
        var nextBilling = new DateTimeOffset(2027, 1, 21, 2, 10, 52, TimeSpan.FromHours(5));
        var client = new FakeMaxioClient
        {
            Customer = new MaxioCustomer { Id = 42, Reference = "eshop-onweb:user-1" },
            Subscriptions = new List<MaxioSubscription>
            {
                new()
                {
                    Id = 21,
                    State = "active",
                    Reference = "eshop-sub:user-1:pro",
                    ProductPriceInCents = 29900,
                    Product = Product(1, "pro", 29900, false, null),
                    CurrentPeriodEndsAt = nextBilling
                }
            }
        };

        var subscriptions = await CreateService(client).GetMySubscriptionsAsync(User, CancellationToken.None);

        Assert.AreEqual(1, subscriptions.Count);
        Assert.AreEqual("pro", subscriptions[0].PlanHandle);
        Assert.AreEqual(299m, subscriptions[0].Price);
        Assert.AreEqual("active", subscriptions[0].State);
        Assert.AreEqual(nextBilling, subscriptions[0].NextBillingAt);
    }

    private static MaxioProduct Product(int id, string? handle, long price, bool requireCard, DateTimeOffset? archived) =>
        new()
        {
            Id = id,
            Handle = handle,
            Name = handle ?? string.Empty,
            PriceInCents = price,
            Interval = 1,
            IntervalUnit = "month",
            RequireCreditCard = requireCard,
            ArchivedAt = archived
        };

    private static SubscriptionPlanDto Plan(string handle) => new()
    {
        Handle = handle,
        Name = handle,
        PriceInCents = 29900,
        Price = 299m,
        Currency = "USD",
        PaymentCollectionMethod = "remittance"
    };

    private static MaxioSubscription Subscription(int id, string reference, string state) => new()
    {
        Id = id,
        Reference = reference,
        State = state,
        ProductPriceInCents = 29900,
        Product = Product(1, "pro", 29900, false, null)
    };

    private sealed class FakeMaxioClient : IMaxioApiClient
    {
        public List<MaxioProduct> Products { get; set; } = new();
        public MaxioSite Site { get; set; } = new() { Currency = "USD", RelationshipInvoicingEnabled = true };
        public MaxioCustomer? Customer { get; set; }
        public List<MaxioSubscription> Subscriptions { get; set; } = new();
        public MaxioSubscription? SubscriptionByReference { get; set; }
        public Func<CreateCustomerRequest, MaxioCustomer>? OnCreateCustomer { get; set; }
        public Func<CreateSubscriptionRequest, MaxioSubscription>? OnCreateSubscription { get; set; }
        public int CreateCustomerCalls { get; private set; }
        public int CreateSubscriptionCalls { get; private set; }

        public Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MaxioProduct>>(Products);

        public Task<MaxioSite?> GetSiteAsync(CancellationToken cancellationToken) => Task.FromResult<MaxioSite?>(Site);

        public Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken) =>
            Task.FromResult(Customer);

        public Task<MaxioCustomer> CreateCustomerAsync(CreateCustomerRequest request, CancellationToken cancellationToken)
        {
            CreateCustomerCalls++;
            return Task.FromResult(OnCreateCustomer is null
                ? new MaxioCustomer { Id = 42, Reference = request.Customer.Reference }
                : OnCreateCustomer(request));
        }

        public Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, CancellationToken cancellationToken) =>
            Task.FromResult(SubscriptionByReference);

        public Task<MaxioSubscription> CreateSubscriptionAsync(CreateSubscriptionRequest request, CancellationToken cancellationToken)
        {
            CreateSubscriptionCalls++;
            return Task.FromResult(OnCreateSubscription is null
                ? Subscription(1, request.Subscription.Reference, "active")
                : OnCreateSubscription(request));
        }

        public Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MaxioSubscription>>(Subscriptions);
    }
}
