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
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class InvalidBillingResponseException : Exception;

internal sealed class MaxioBilling(MaxioAdvancedBillingClient client, MaxioSettings settings)
{
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var plans = new List<SubscriptionPlan>();
        for (int page = 1; page <= 50; page++)
        {
            var products = await client.ProductFamilies.ListProductsForProductFamily(new ListProductsForProductFamilyRequest
            {
                ProductFamilyId = "handle:" + settings.ProductFamilyHandle,
                Page = page, PerPage = pageSize, IncludeArchived = false
            }, cancellationToken: ct);

            if (products == null)
                throw new InvalidBillingResponseException();

            foreach (var item in products)
            {
                var product = item?.Product ?? throw new InvalidBillingResponseException();
                if (product.ProductFamily?.Handle == settings.ProductFamilyHandle &&
                    product.ProductFamily.ArchivedAt is null && product.ArchivedAt is null &&
                    !string.IsNullOrWhiteSpace(product.Handle) && product.Interval is > 0)
                {
                    plans.Add(ToPlan(product));
                }
            }
            if (products.Count < pageSize)
                return plans;
        }

        // An incomplete catalog must never be used to authorize enrollment.
        throw new InvalidBillingResponseException();
    }

    public async Task<int?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return CustomerId(response, reference);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<int> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var response = await client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = "eShop", LastName = "Shopper", Email = email, Reference = reference
                }
            }
        }, WriteOptions, ct);
        return CustomerId(response, reference);
    }

    private static int CustomerId(CustomerResponse response, string reference) =>
        response?.Customer is { Id: > 0 } customer && customer.Reference == reference
            ? customer.Id.Value
            : throw new InvalidBillingResponseException();

    public async Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var rows = await client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);

        if (rows == null)
            throw new InvalidBillingResponseException();

        return rows.Select(row => row?.Subscription ?? throw new InvalidBillingResponseException())
            .Where(s => s.Product?.ProductFamily?.Handle == settings.ProductFamilyHandle)
            .Select(s => ToSubscription(s, customerId)).ToList();
    }

    public async Task<ShopperSubscription> CreateSubscriptionAsync(int customerId, string handle,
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
                    Reference = reference,
                    PaymentCollectionMethod = CollectionMethod.Remittance
                }
            }
        }, WriteOptions, ct);
        var subscription = response?.Subscription;
        if (subscription?.Product?.Handle != handle ||
            subscription.Product.ProductFamily?.Handle != settings.ProductFamilyHandle)
            throw new InvalidBillingResponseException();

        return ToSubscription(subscription, customerId);
    }

    private static ShopperSubscription ToSubscription(Subscription s, int customerId)
    {
        if (s.Id is not > 0 || s.State is null || s.Product is null || s.Customer?.Id != customerId)
            throw new InvalidBillingResponseException();

        // A subscription may still be on an older price than today's catalog.
        var plan = ToPlan(s.Product, s.ProductPriceInCents);
        return new ShopperSubscription(s.Id.Value, plan, s.State.Value, s.NextAssessmentAt ?? s.CurrentPeriodEndsAt, s.Currency);
    }

    private static SubscriptionPlan ToPlan(Product product, long? subscribedPrice = null)
    {
        var price = subscribedPrice ?? product.PriceInCents;
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            price is not >= 0 || product.Interval is not > 0 || product.IntervalUnit is null)
            throw new InvalidBillingResponseException();

        return new SubscriptionPlan(product.Handle, product.Name, price.Value,
            product.Interval.Value, product.IntervalUnit.Value);
    }
}
