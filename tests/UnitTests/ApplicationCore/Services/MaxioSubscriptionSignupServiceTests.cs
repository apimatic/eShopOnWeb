using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services;

public class MaxioSubscriptionSignupServiceTests
{
    private const string UserId = "11111111-2222-3333-4444-555555555555";
    private const string Email = "demouser@microsoft.com";
    private const string UserName = "demouser@microsoft.com";
    private const string ProductHandle = "eshop-pro";

    [Fact]
    public async Task ListSubscriptionPlans_FiltersArchivedProducts()
    {
        var client = new FakeBillingClient();
        client.Products.Add(Product("eshop-pro", "Pro Plan"));
        client.Products.Add(Product("basic-plan", "Basic Plan", archived: DateTimeOffset.UtcNow));
        var service = BuildService(client);

        var plans = await service.ListSubscriptionPlansAsync();

        Assert.Single(plans);
        Assert.Equal("eshop-pro", plans[0].Handle);
        Assert.Equal("eshop-subscribe", client.ListedFamilyHandle);
    }

    [Fact]
    public async Task Subscribe_NewUser_CreatesCustomerAndSubscription()
    {
        var client = new FakeBillingClient();
        client.Products.Add(Product(ProductHandle, "Pro Plan"));
        var service = BuildService(client);

        var subscription = await service.SubscribeAsync(UserId, Email, UserName, ProductHandle);

        Assert.Equal("eshop-" + UserId, client.CreatedCustomer?.Reference);
        Assert.Equal(Email, client.CreatedCustomer?.Email);
        Assert.Equal(1, client.Customers.Count);
        Assert.Equal("remittance", client.CreatedSubscriptionDetails?.PaymentCollectionMethod);
        Assert.Equal("eshop-" + UserId + "-" + ProductHandle, client.CreatedSubscriptionDetails?.Reference);
        Assert.Equal(77, subscription.Id);
    }

    [Fact]
    public async Task Subscribe_ExistingCustomer_ReusesItWithoutCreating()
    {
        var client = new FakeBillingClient();
        client.Products.Add(Product(ProductHandle, "Pro Plan"));
        client.Customers.Add(new MaxioCustomer { Id = 42, Reference = "eshop-" + UserId, Email = Email });
        var service = BuildService(client);

        await service.SubscribeAsync(UserId, Email, UserName, ProductHandle);

        Assert.Null(client.CreatedCustomer);
        Assert.Equal(42, client.CustomerSubscriptionListCalls.Single());
    }

    [Fact]
    public async Task Subscribe_ExistingProvisionedSubscription_ReturnsItWithoutCreating()
    {
        var client = new FakeBillingClient();
        client.Products.Add(Product(ProductHandle, "Pro Plan"));
        client.Customers.Add(new MaxioCustomer { Id = 42, Reference = "eshop-" + UserId });
        client.Subscriptions.Add(new MaxioSubscription
        {
            Id = 99,
            Reference = "eshop-" + UserId + "-" + ProductHandle,
            State = "active",
            CustomerId = 42,
            Product = Product(ProductHandle, "Pro Plan"),
        });
        var service = BuildService(client);

        var subscription = await service.SubscribeAsync(UserId, Email, UserName, ProductHandle);

        Assert.Equal(99, subscription.Id);
        Assert.Null(client.CreatedSubscriptionDetails);
    }

    [Fact]
    public async Task Subscribe_CanceledSubscriptionForSameProduct_AllowsNewSubscription()
    {
        var client = new FakeBillingClient();
        client.Products.Add(Product(ProductHandle, "Pro Plan"));
        client.Customers.Add(new MaxioCustomer { Id = 42, Reference = "eshop-" + UserId });
        client.Subscriptions.Add(new MaxioSubscription
        {
            Id = 99,
            Reference = "eshop-" + UserId + "-" + ProductHandle,
            State = "canceled",
            CustomerId = 42,
            Product = Product(ProductHandle, "Pro Plan"),
        });
        var service = BuildService(client);

        var subscription = await service.SubscribeAsync(UserId, Email, UserName, ProductHandle);

        Assert.NotNull(client.CreatedSubscriptionDetails);
        Assert.NotEqual("eshop-" + UserId + "-" + ProductHandle, client.CreatedSubscriptionDetails!.Reference);
        Assert.StartsWith("eshop-" + UserId + "-" + ProductHandle + "-re", client.CreatedSubscriptionDetails.Reference);
        Assert.Equal(77, subscription.Id);
    }

    [Fact]
    public async Task Subscribe_CustomerCreateConflict_AdoptsWinner()
    {
        var client = new FakeBillingClient();
        client.Products.Add(Product(ProductHandle, "Pro Plan"));
        client.FailFirstCustomerCreateWith = new MaxioApiException(422, new[] { "Reference: must be unique - that value has been taken." });
        var service = BuildService(client);

        var subscription = await service.SubscribeAsync(UserId, Email, UserName, ProductHandle);

        // The fake adopts the "winner" after the conflict, so the signup completes on the existing customer.
        Assert.NotNull(subscription);
        Assert.Equal(42, client.CustomerSubscriptionListCalls.Single());
    }

    [Fact]
    public async Task Subscribe_SubscriptionCreateConflict_ReturnsRaceWinner()
    {
        var client = new FakeBillingClient();
        client.Products.Add(Product(ProductHandle, "Pro Plan"));
        client.Customers.Add(new MaxioCustomer { Id = 42, Reference = "eshop-" + UserId });
        client.FailFirstSubscriptionCreateWith = new MaxioApiException(422, new[] { "Reference: must be unique - that value has been taken." });
        var service = BuildService(client);

        var subscription = await service.SubscribeAsync(UserId, Email, UserName, ProductHandle);

        Assert.Equal(88, subscription.Id);
        Assert.Equal("active", subscription.State);
    }

    [Fact]
    public async Task Subscribe_ProductRequiresCreditCard_LeavesCollectionMethodToSiteDefault()
    {
        var client = new FakeBillingClient();
        client.Products.Add(Product(ProductHandle, "Pro Plan", requireCreditCard: true));
        var service = BuildService(client);

        await service.SubscribeAsync(UserId, Email, UserName, ProductHandle);

        Assert.Null(client.CreatedSubscriptionDetails?.PaymentCollectionMethod);
    }

    [Fact]
    public async Task Subscribe_UnknownProduct_Throws()
    {
        var client = new FakeBillingClient();
        var service = BuildService(client);

        await Assert.ThrowsAsync<MaxioApiException>(() => service.SubscribeAsync(UserId, Email, UserName, "no-such-plan"));
    }

    [Fact]
    public async Task Subscribe_InvalidProductHandle_Throws()
    {
        var client = new FakeBillingClient();
        var service = BuildService(client);

        await Assert.ThrowsAsync<ArgumentException>(() => service.SubscribeAsync(UserId, Email, UserName, "not a handle!"));
    }

    [Fact]
    public async Task ListMySubscriptions_WithoutCustomer_ReturnsEmpty()
    {
        var client = new FakeBillingClient();
        var service = BuildService(client);

        var subscriptions = await service.ListMySubscriptionsAsync(UserId);

        Assert.Empty(subscriptions);
        Assert.Empty(client.CustomerSubscriptionListCalls);
    }

    [Fact]
    public async Task ListMySubscriptions_WithCustomer_ReturnsThemNewestFirst()
    {
        var client = new FakeBillingClient();
        client.Customers.Add(new MaxioCustomer { Id = 42, Reference = "eshop-" + UserId });
        client.Subscriptions.Add(new MaxioSubscription { Id = 1, State = "canceled", CustomerId = 42 });
        client.Subscriptions.Add(new MaxioSubscription { Id = 2, State = "active", CustomerId = 42 });
        var service = BuildService(client);

        var subscriptions = await service.ListMySubscriptionsAsync(UserId);

        Assert.Equal(new[] { 2, 1 }, subscriptions.Select(s => s.Id).ToArray());
    }

    [Fact]
    public async Task MissingProductFamilyHandle_ThrowsNotConfigured()
    {
        var client = new FakeBillingClient();
        var service = new MaxioSubscriptionSignupService(client, Options.Create(new MaxioSettings { ApiKey = "k", Subdomain = "s" }));

        await Assert.ThrowsAsync<MaxioNotConfiguredException>(() => service.ListSubscriptionPlansAsync());
    }

    private static MaxioSubscriptionSignupService BuildService(FakeBillingClient client) =>
        new(client, Options.Create(new MaxioSettings
        {
            ApiKey = "test-key",
            Subdomain = "test-site",
            ProductFamilyHandle = "eshop-subscribe",
        }));

    private static MaxioProduct Product(string handle, string name, bool requireCreditCard = false, DateTimeOffset? archived = null) =>
        new()
        {
            Id = handle == "eshop-pro" ? 7 : 8,
            Handle = handle,
            Name = name,
            PriceInCents = 29900,
            Interval = 1,
            IntervalUnit = "month",
            RequireCreditCard = requireCreditCard,
            ArchivedAt = archived,
        };

    private class FakeBillingClient : IMaxioBillingClient
    {
        public List<MaxioProduct> Products { get; } = new();
        public List<MaxioCustomer> Customers { get; } = new();
        public List<MaxioSubscription> Subscriptions { get; } = new();
        public List<int> CustomerSubscriptionListCalls { get; } = new();
        public string? ListedFamilyHandle { get; private set; }
        public MaxioCustomerDetails? CreatedCustomer { get; private set; }
        public MaxioSubscriptionDetails? CreatedSubscriptionDetails { get; private set; }
        public MaxioApiException? FailFirstCustomerCreateWith { get; set; }
        public MaxioApiException? FailFirstSubscriptionCreateWith { get; set; }

        public Task<MaxioSiteInfo> GetSiteInfoAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new MaxioSiteInfo { RelationshipInvoicingEnabled = true, DefaultPaymentCollectionMethod = "automatic" });

        public Task<IReadOnlyList<MaxioProduct>> ListProductFamilyProductsAsync(string productFamilyHandle, CancellationToken cancellationToken = default)
        {
            ListedFamilyHandle = productFamilyHandle;
            return Task.FromResult<IReadOnlyList<MaxioProduct>>(Products.ToList());
        }

        public Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default) =>
            Task.FromResult(Customers.FirstOrDefault(c => c.Reference == reference));

        public Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerDetails details, CancellationToken cancellationToken = default)
        {
            if (FailFirstCustomerCreateWith != null)
            {
                var failure = FailFirstCustomerCreateWith;
                FailFirstCustomerCreateWith = null;
                Customers.Add(new MaxioCustomer { Id = 42, Reference = details.Reference, Email = details.Email });
                return Task.FromException<MaxioCustomer>(failure);
            }

            if (Customers.Any(c => c.Reference == details.Reference))
            {
                return Task.FromException<MaxioCustomer>(new MaxioApiException(422, new[] { "Reference: must be unique - that value has been taken." }));
            }

            var customer = new MaxioCustomer
            {
                Id = Customers.Count + 1,
                Reference = details.Reference,
                Email = details.Email,
                FirstName = details.FirstName,
                LastName = details.LastName,
                Organization = details.Organization,
            };
            Customers.Add(customer);
            CreatedCustomer = details;
            return Task.FromResult(customer);
        }

        public Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(int customerId, CancellationToken cancellationToken = default)
        {
            CustomerSubscriptionListCalls.Add(customerId);
            return Task.FromResult<IReadOnlyList<MaxioSubscription>>(
                Subscriptions.Where(s => s.CustomerId == customerId).ToList());
        }

        public Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionDetails details, CancellationToken cancellationToken = default)
        {
            if (FailFirstSubscriptionCreateWith != null)
            {
                var failure = FailFirstSubscriptionCreateWith;
                FailFirstSubscriptionCreateWith = null;
                Subscriptions.Add(new MaxioSubscription
                {
                    Id = 88,
                    Reference = details.Reference,
                    State = "active",
                    CustomerId = 42,
                    Product = Products.FirstOrDefault(p => p.Handle == details.ProductHandle),
                });
                return Task.FromException<MaxioSubscription>(failure);
            }

            if (Subscriptions.Any(s => s.Reference == details.Reference))
            {
                return Task.FromException<MaxioSubscription>(new MaxioApiException(422, new[] { "Reference: must be unique - that value has been taken." }));
            }

            CreatedSubscriptionDetails = details;
            var subscription = new MaxioSubscription
            {
                Id = 77,
                Reference = details.Reference,
                State = "active",
                CustomerId = 42,
                Product = Products.FirstOrDefault(p => p.Handle == details.ProductHandle),
                ProductPriceInCents = 29900,
            };
            Subscriptions.Add(subscription);
            return Task.FromResult(subscription);
        }
    }
}