using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed record BillingCustomer(int Id);

internal sealed class MaxioBilling(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings)
{
    private readonly string _family = settings.Value.ProductFamilyHandle;

    public async Task<IReadOnlyList<SubscriptionPlan>> PlansAsync(CancellationToken token)
    {
        const int pageSize = 200;
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; page <= 50; page++)
        {
            var items = await client.ProductFamilies.ListProductsForProductFamily(new()
            {
                ProductFamilyId = "handle:" + _family,
                Page = page,
                PerPage = pageSize,
                IncludeArchived = false
            }, cancellationToken: token);

            foreach (var item in items)
            {
                var product = item?.Product ?? throw new InvalidDataException();
                if (product.ArchivedAt != null || product.RequireCreditCard == true ||
                    string.IsNullOrWhiteSpace(product.Handle) ||
                    (product.ProductFamily?.Handle is string family && family != _family))
                    continue;

                plans.Add(ToPlan(product));
            }
            if (items.Count < pageSize)
                return plans;
        }
        throw new IncompleteCatalogException();
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken token)
    {
        try
        {
            var response = await client.Customers.ReadCustomerByReference(new() { Reference = reference },
                cancellationToken: token);
            return ReadCustomer(response, reference);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<BillingCustomer> CreateCustomerAsync(string reference, string email, CancellationToken token)
    {
        var response = await client.Customers.CreateCustomer(new()
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = "eShop",
                    LastName = "Shopper",
                    Email = email,
                    Reference = reference
                }
            }
        }, cancellationToken: token);
        return ReadCustomer(response, reference);
    }

    public async Task<IReadOnlyList<Subscription>> SubscriptionsAsync(int customerId, CancellationToken token)
    {
        var items = await client.Customers.ListCustomerSubscriptions(new() { CustomerId = customerId },
            cancellationToken: token);
        var results = new List<Subscription>();
        foreach (var item in items)
        {
            var subscription = item?.Subscription ?? throw new InvalidDataException();
            if (subscription.Customer?.Id is int owner && owner != customerId)
                throw new InvalidDataException();
            if (subscription.Product == null)
                continue;
            if (string.IsNullOrWhiteSpace(subscription.Product.ProductFamily?.Handle))
                throw new InvalidDataException();
            if (subscription.Product.ProductFamily.Handle == _family)
                results.Add(subscription);
        }
        return results;
    }

    public async Task<ShopperSubscription> CreateSubscriptionAsync(int customerId, string handle,
        string reference, CancellationToken token)
    {
        var response = await client.Subscriptions.CreateSubscription(new()
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    CustomerId = customerId,
                    ProductHandle = handle,
                    PaymentCollectionMethod = CollectionMethod.Remittance,
                    ReceivesInvoiceEmails = "false",
                    Reference = reference
                }
            }
        }, cancellationToken: token);
        var result = response?.Subscription;
        if (result?.Product?.Handle != handle || result.Customer?.Id != customerId || result.Reference != reference)
            throw new InvalidDataException();
        return ToSubscription(result);
    }

    public static ShopperSubscription ToSubscription(Subscription subscription)
    {
        if (subscription.Id is not > 0 || subscription.Product == null || subscription.State == null)
            throw new InvalidDataException();

        return new ShopperSubscription(subscription.Id.Value, ToPlan(subscription.Product),
            subscription.State.Value, subscription.NextAssessmentAt, subscription.Currency);
    }

    private static BillingCustomer ReadCustomer(CustomerResponse response, string reference)
    {
        if (response?.Customer?.Id is not > 0 || response.Customer.Reference != reference)
            throw new InvalidDataException();
        return new BillingCustomer(response.Customer.Id.Value);
    }

    private static SubscriptionPlan ToPlan(Product product)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            product.PriceInCents is not >= 0 || product.Interval is not > 0 || product.IntervalUnit == null)
            throw new InvalidDataException();

        return new SubscriptionPlan(product.Handle, product.Name, product.PriceInCents.Value,
            product.Interval.Value, product.IntervalUnit.Value);
    }
}

internal sealed class IncompleteCatalogException : Exception;
