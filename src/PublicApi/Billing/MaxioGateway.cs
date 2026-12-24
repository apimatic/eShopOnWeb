using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed record SubscriptionPlan(string Handle, string Name, long PriceInCents, int Interval, string IntervalUnit);
public sealed record AccountSubscription(int Id, SubscriptionPlan Plan, string State, DateTimeOffset? NextBillingDate, string? Currency)
{
    internal string? Reference { get; init; }
}

internal sealed class InvalidBillingResponseException : Exception;

public sealed record BillingCustomer(int Id);

public sealed class MaxioGateway(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings)
{
    private readonly string _family = settings.Value.ProductFamilyHandle!;

    public async Task<List<SubscriptionPlan>> ListPlansAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var plans = new List<SubscriptionPlan>();
        var handles = new HashSet<string>(StringComparer.Ordinal);
        for (var page = 1; page <= 100; page++)
        {
            var products = await client.Products.ListProducts(new()
            {
                Page = page, PerPage = pageSize, IncludeArchived = false
            }, cancellationToken: ct);
            foreach (var item in products)
            {
                var product = item?.Product ?? throw new InvalidBillingResponseException();
                if (product.ProductFamily?.Handle != _family || product.ArchivedAt != null ||
                    product.ProductFamily.ArchivedAt != null || product.RequireCreditCard == true)
                    continue;

                var plan = ToPlan(product);
                if (!handles.Add(plan.Handle)) throw new InvalidBillingResponseException();
                plans.Add(plan);
            }
            if (products.Count < pageSize) return plans;
        }
        // Never publish or accept selections from a truncated catalog.
        throw new InvalidBillingResponseException();
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var result = await client.Customers.ReadCustomerByReference(new() { Reference = reference }, cancellationToken: ct);
            return CustomerId(result.Customer, reference);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<BillingCustomer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var result = await client.Customers.CreateCustomer(new()
        {
            Body = new CreateCustomerRequest
            {
                // Identity stores no personal names; do not invent them from an email address.
                Customer = new CreateCustomer
                {
                    FirstName = "eShop", LastName = "Shopper", Email = email, Reference = reference
                }
            }
        }, cancellationToken: ct);
        return CustomerId(result.Customer, reference);
    }

    public async Task<List<AccountSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var results = await client.Customers.ListCustomerSubscriptions(new() { CustomerId = customerId }, cancellationToken: ct);
        var subscriptions = new List<AccountSubscription>();
        foreach (var item in results)
        {
            var subscription = item?.Subscription ?? throw new InvalidBillingResponseException();
            if (subscription.Product == null) continue; // Component-only enrollment.
            if (subscription.Product.ProductFamily?.Handle is not string family) throw new InvalidBillingResponseException();
            if (family == _family) subscriptions.Add(ToSubscription(subscription, customerId));
        }
        return subscriptions;
    }

    public async Task<AccountSubscription> CreateSubscriptionAsync(int customerId, string handle, string reference, CancellationToken ct)
    {
        var result = await client.Subscriptions.CreateSubscription(new()
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = handle, CustomerId = customerId, Reference = reference,
                    PaymentCollectionMethod = CollectionMethod.Remittance
                }
            }
        }, cancellationToken: ct);
        var subscription = result.Subscription;
        if (subscription?.Product?.Handle != handle || subscription.Product.ProductFamily?.Handle != _family ||
            subscription.Reference != null && subscription.Reference != reference)
            throw new InvalidBillingResponseException();
        return ToSubscription(subscription, customerId);
    }

    private static BillingCustomer CustomerId(Customer customer, string reference) =>
        customer.Id is > 0 && customer.Reference == reference ? new(customer.Id.Value) : throw new InvalidBillingResponseException();

    private static SubscriptionPlan ToPlan(Product product)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            product.PriceInCents is not >= 0 || product.Interval is not > 0 || product.IntervalUnit == null)
            throw new InvalidBillingResponseException();
        return new(product.Handle, product.Name, product.PriceInCents.Value, product.Interval.Value, product.IntervalUnit.Value);
    }

    private static AccountSubscription ToSubscription(Subscription subscription, int customerId)
    {
        if (subscription.Id is not > 0 || subscription.Product == null || subscription.State == null ||
            subscription.Customer?.Id != customerId)
            throw new InvalidBillingResponseException();
        return new(subscription.Id.Value, ToPlan(subscription.Product), subscription.State.Value,
            subscription.NextAssessmentAt, subscription.Currency) { Reference = subscription.Reference };
    }
}
