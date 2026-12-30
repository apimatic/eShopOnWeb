using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscriptionPlan(string Handle, string Name, long PriceInCents, int Interval, string IntervalUnit);
public sealed record SubscriptionDto(int Id, SubscriptionPlan Plan, string? Currency, string State,
    DateTimeOffset? NextBillingDate);

internal sealed class SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> options,
    BillingClaims claims)
{
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };
    private readonly string _family = options.Value.ProductFamilyHandle;

    public async Task<List<SubscriptionPlan>> ListPlansAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; page <= 50; page++)
        {
            var products = await client.Products.ListProducts(new()
            {
                Page = page, PerPage = pageSize, IncludeArchived = false
            }, cancellationToken: ct);

            foreach (var item in products)
            {
                var product = item?.Product ?? throw new InvalidBillingResponseException();
                if (product.ProductFamily?.Handle == _family && product.ProductFamily.ArchivedAt == null
                    && product.ArchivedAt == null && product.RequireCreditCard != true
                    && !string.IsNullOrWhiteSpace(product.Handle))
                    plans.Add(Plan(product));
            }
            if (products.Count < pageSize) return plans;
        }
        throw new InvalidBillingResponseException();
    }

    public async Task<SubscriptionDto?> SubscribeAsync(ApplicationUser user, string handle, CancellationToken ct)
    {
        var plans = await ListPlansAsync(ct);
        if (!plans.Any(p => p.Handle == handle)) return null;

        var reference = CustomerReference(user);
        var customer = await claims.GetOrCreateAsync(reference, null,
            () => FindCustomerAsync(reference, ct),
            async _ =>
            {
                var response = await client.Customers.CreateCustomer(new()
                {
                    Body = new CreateCustomerRequest
                    {
                        Customer = new CreateCustomer
                        {
                            FirstName = "eShop", LastName = "Shopper",
                            Email = user.Email!, Reference = reference
                        }
                    }
                }, WriteOptions, ct);
                return ValidateCustomer(response.Customer, reference);
            }, c => c.Id!.Value, ct);

        return await claims.GetOrCreateAsync(reference, handle,
            async () => (await ListAsync(customer, ct)).FirstOrDefault(s => s.Plan.Handle == handle),
            async key =>
            {
                var response = await client.Subscriptions.CreateSubscription(new()
                {
                    Body = new CreateSubscriptionRequest
                    {
                        Subscription = new CreateSubscription
                        {
                            CustomerId = customer.Id,
                            ProductHandle = handle,
                            Reference = key,
                            PaymentCollectionMethod = CollectionMethod.Remittance
                        }
                    }
                }, WriteOptions, ct);
                var subscription = Project(response.Subscription, customer);
                if (subscription.Plan.Handle != handle) throw new InvalidBillingResponseException();
                return subscription;
            }, s => s.Id, ct);
    }

    public async Task<List<SubscriptionDto>> MySubscriptionsAsync(ApplicationUser user, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(CustomerReference(user), ct);
        return customer == null ? [] : await ListAsync(customer, ct);
    }

    public async Task<int?> ReconcileAsync(BillingClaim claim, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(claim.CustomerReference, ct);
        if (customer == null || claim.ProductHandle == null) return customer?.Id;

        var subscriptions = await ReadSubscriptionsAsync(customer, ct);
        var match = subscriptions.FirstOrDefault(s => s.Subscription?.Reference == claim.Id)
            ?? subscriptions.FirstOrDefault(s => s.Subscription?.Product?.Handle == claim.ProductHandle);
        return match == null ? null : Project(match.Subscription, customer).Id;
    }

    private static string CustomerReference(ApplicationUser user) => $"eshop-{user.Id}";

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await client.Customers.ReadCustomerByReference(new() { Reference = reference },
                cancellationToken: ct);
            return ValidateCustomer(response.Customer, reference);
        }
        catch (ApiException<RawError> e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private static Customer ValidateCustomer(Customer? customer, string reference) =>
        customer is { Id: > 0 } && customer.Reference == reference
            ? customer : throw new InvalidBillingResponseException();

    private Task<IReadOnlyList<SubscriptionResponse>> ReadSubscriptionsAsync(Customer customer, CancellationToken ct) =>
        client.Customers.ListCustomerSubscriptions(new() { CustomerId = customer.Id!.Value }, cancellationToken: ct);

    private async Task<List<SubscriptionDto>> ListAsync(Customer customer, CancellationToken ct)
    {
        var subscriptions = await ReadSubscriptionsAsync(customer, ct);
        var results = new List<SubscriptionDto>();
        foreach (var item in subscriptions)
        {
            var subscription = item?.Subscription ?? throw new InvalidBillingResponseException();
            // Maxio also supports subscriptions with no associated product.
            if (subscription.Product?.ProductFamily?.Handle == _family)
                results.Add(Project(subscription, customer));
        }
        return results;
    }

    private SubscriptionDto Project(Subscription? subscription, Customer owner)
    {
        if (subscription is not { Id: > 0, State: not null, Product: not null, Customer: not null }
            || subscription.Customer.Id != owner.Id || subscription.Product.ProductFamily?.Handle != _family
            || (subscription.Customer.Reference != null && subscription.Customer.Reference != owner.Reference))
            throw new InvalidBillingResponseException();

        return new SubscriptionDto(subscription.Id.Value, Plan(subscription.Product, subscription.ProductPriceInCents),
            subscription.Currency, subscription.State.Value, subscription.NextAssessmentAt);
    }

    private static SubscriptionPlan Plan(Product product, long? subscribedPrice = null)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name)
            || product.Interval is not > 0 || product.IntervalUnit == null
            || (subscribedPrice ?? product.PriceInCents) is not long price)
            throw new InvalidBillingResponseException();

        return new SubscriptionPlan(product.Handle, product.Name, price, product.Interval.Value, product.IntervalUnit.Value);
    }
}
