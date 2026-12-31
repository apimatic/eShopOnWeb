using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class BillingDataException : Exception;

public sealed class MaxioBilling(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings)
{
    private static readonly RequestOptions Write = new() { MaxRetries = 0 };
    private readonly string _family = settings.Value.ProductFamilyHandle;

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var plans = new List<SubscriptionPlan>();
        for (int page = 1; page <= 50; page++)
        {
            var products = await client.Products.ListProducts(new ListProductsRequest
            {
                Page = page, PerPage = pageSize, IncludeArchived = false
            }, cancellationToken: ct) ?? throw new BillingDataException();

            foreach (var item in products)
            {
                var product = item?.Product ?? throw new BillingDataException();
                if (product.ProductFamily?.Handle == _family && product.ProductFamily.ArchivedAt == null &&
                    product.ArchivedAt == null && product.RequireCreditCard != true &&
                    !string.IsNullOrWhiteSpace(product.Handle))
                {
                    plans.Add(ToPlan(product));
                }
            }

            if (products.Count < pageSize)
                return plans;
        }

        // Never authorize a purchase against an incomplete catalog.
        throw new BillingDataException();
    }

    public async Task<int?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var result = await client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return CustomerId(result, reference);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<int> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var result = await client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    Reference = reference,
                    Email = email,
                    // ApplicationUser has no personal name fields.
                    FirstName = "eShop",
                    LastName = "Shopper"
                }
            }
        }, Write, ct);
        return CustomerId(result, reference);
    }

    private static int CustomerId(CustomerResponse? response, string reference) =>
        response?.Customer is { Id: > 0 } customer && customer.Reference == reference
            ? customer.Id.Value : throw new BillingDataException();

    public async Task<IReadOnlyList<SubscriptionDetails>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var rows = await client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct)
            ?? throw new BillingDataException();

        var result = new List<SubscriptionDetails>();
        foreach (var row in rows)
        {
            var subscription = row?.Subscription ?? throw new BillingDataException();
            // A customer can also have component-only subscriptions or products from other families.
            if (subscription.Product == null)
                continue;
            if (subscription.Product.ProductFamily?.Handle == null)
                throw new BillingDataException();
            if (subscription.Product.ProductFamily.Handle == _family)
                result.Add(ToDetails(subscription, customerId));
        }
        return result;
    }

    public async Task<SubscriptionDetails> CreateSubscriptionAsync(int customerId, string handle,
        string reference, CancellationToken ct)
    {
        var response = await client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    CustomerId = customerId,
                    ProductHandle = handle,
                    // Invoice the balance without attempting an automatic card charge.
                    PaymentCollectionMethod = CollectionMethod.Remittance,
                    Reference = reference
                }
            }
        }, Write, ct);
        var subscription = response?.Subscription ?? throw new BillingDataException();
        if (subscription.Product?.Handle != handle || subscription.Product?.ProductFamily?.Handle != _family ||
            (subscription.Reference != null && subscription.Reference != reference))
            throw new BillingDataException();
        return ToDetails(subscription, customerId);
    }

    private static SubscriptionPlan ToPlan(Product product)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            product.PriceInCents is not >= 0 || product.Interval is not > 0 ||
            string.IsNullOrWhiteSpace(product.IntervalUnit?.Value))
            throw new BillingDataException();

        return new SubscriptionPlan(product.Handle, product.Name, product.PriceInCents.Value,
            product.Interval.Value, product.IntervalUnit.Value);
    }

    private static SubscriptionDetails ToDetails(Subscription subscription, int customerId)
    {
        if (subscription.Id is not > 0 || subscription.Customer?.Id != customerId ||
            subscription.Product == null || string.IsNullOrWhiteSpace(subscription.State?.Value))
            throw new BillingDataException();

        return new SubscriptionDetails(subscription.Id.Value, ToPlan(subscription.Product), subscription.Currency,
            subscription.State.Value, subscription.NextAssessmentAt);
    }
}
