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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class MaxioBilling(MaxioAdvancedBillingClient client, MaxioSettings settings)
{
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };

    public async Task<List<SubscriptionPlan>> ListPlansAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; page <= 50; page++)
        {
            var products = await client.Products.ListProducts(new ListProductsRequest
            {
                Page = page, PerPage = pageSize, IncludeArchived = false
            }, cancellationToken: ct);

            foreach (var item in products)
            {
                var product = item?.Product ?? throw new InvalidBillingResponseException();
                if (product.ProductFamily?.Handle == settings.ProductFamilyHandle &&
                    product.ProductFamily.ArchivedAt == null && product.ArchivedAt == null &&
                    !string.IsNullOrWhiteSpace(product.Handle) && product.RequireCreditCard != true &&
                    product.RequireBillingAddress != true && product.RequireShippingAddress != true)
                {
                    plans.Add(Plan(product, product.PriceInCents));
                }
            }

            if (products.Count < pageSize)
                return plans;
        }

        throw new InvalidBillingResponseException();
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var result = await client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return CustomerId(result.Customer, reference);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<BillingCustomer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var result = await client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    Reference = reference, Email = email, FirstName = "eShop", LastName = "Shopper"
                }
            }
        }, WriteOptions, ct);
        return CustomerId(result.Customer, reference);
    }

    private static BillingCustomer CustomerId(Customer customer, string reference) =>
        customer.Id is > 0 && customer.Reference == reference
            ? new(customer.Id.Value) : throw new InvalidBillingResponseException();

    public async Task<List<SubscriptionDetails>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var subscriptions = await client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);

        var result = new List<SubscriptionDetails>();
        foreach (var item in subscriptions)
        {
            var subscription = item?.Subscription ?? throw new InvalidBillingResponseException();
            // A customer can also have component-only subscriptions without a plan.
            if (subscription.Product != null)
                result.Add(Details(subscription, customerId));
        }
        return result;
    }

    public async Task<SubscriptionDetails> CreateSubscriptionAsync(int customerId, string handle,
        string reference, CancellationToken ct)
    {
        var result = await client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    CustomerId = customerId, ProductHandle = handle, Reference = reference,
                    PaymentCollectionMethod = CollectionMethod.Remittance
                }
            }
        }, WriteOptions, ct);
        if (result.Subscription?.Product?.Handle != handle)
            throw new InvalidBillingResponseException();

        return Details(result.Subscription, customerId);
    }

    private static SubscriptionDetails Details(Subscription subscription, int customerId)
    {
        if (subscription.Customer?.Id != customerId || subscription.Id is not > 0 ||
            subscription.Product == null || subscription.State == null)
            throw new InvalidBillingResponseException();

        var plan = Plan(subscription.Product, subscription.ProductPriceInCents ?? subscription.Product.PriceInCents);
        return new(subscription.Id.Value, plan, subscription.State.Value, subscription.NextAssessmentAt,
            subscription.Currency);
    }

    private static SubscriptionPlan Plan(Product product, long? price)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            price is not >= 0 || product.Interval is not > 0 || product.IntervalUnit == null)
            throw new InvalidBillingResponseException();

        return new(product.Handle, product.Name, price.Value, product.Interval.Value, product.IntervalUnit.Value);
    }
}
