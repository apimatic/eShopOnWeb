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
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class MaxioBilling(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> options)
{
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };
    private readonly string _family = options.Value.ProductFamilyHandle;

    public async Task<PlanList> PlansAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var plans = new Dictionary<string, Plan>(StringComparer.Ordinal);
        for (var page = 1; page <= 50; page++)
        {
            var items = await client.Products.ListProducts(new ListProductsRequest
            {
                Page = page, PerPage = pageSize, IncludeArchived = false
            }, cancellationToken: ct) ?? throw BillingException.InvalidResponse();

            foreach (var item in items)
            {
                var product = item?.Product ?? throw BillingException.InvalidResponse();
                if (product.ProductFamily?.Handle == _family && product.ProductFamily.ArchivedAt == null
                    && product.ArchivedAt == null && product.RequireCreditCard != true
                    && !string.IsNullOrWhiteSpace(product.Handle))
                {
                    plans[product.Handle] = ToPlan(product);
                }
            }
            if (items.Count < pageSize)
                return new PlanList(plans.Values.ToArray(), IsTruncated: false);
        }
        return new PlanList(plans.Values.ToArray(), IsTruncated: true);
    }

    public async Task<int?> CustomerAsync(string userId, CancellationToken ct)
    {
        try
        {
            var response = await client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = userId }, cancellationToken: ct);
            return CustomerId(response, userId);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<int> CreateCustomerAsync(ApplicationUser user, CancellationToken ct)
    {
        // Identity stores an email but has no given/family name fields.
        var response = await client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    Reference = user.Id, Email = user.Email!,
                    FirstName = user.Email!.Split('@')[0], LastName = "Shopper"
                }
            }
        }, WriteOptions, ct);
        return CustomerId(response, user.Id);
    }

    private static int CustomerId(CustomerResponse? response, string userId) =>
        response?.Customer is { Id: > 0 } customer && customer.Reference == userId
            ? customer.Id.Value : throw BillingException.InvalidResponse();

    public async Task<SubscriptionList> SubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var items = await client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct)
            ?? throw BillingException.InvalidResponse();

        var results = new List<SubscriptionDetails>();
        foreach (var item in items)
        {
            var subscription = item?.Subscription ?? throw BillingException.InvalidResponse();
            if (subscription.Product == null) continue; // Component-only subscription.
            if (subscription.Product.ProductFamily?.Handle == null) throw BillingException.InvalidResponse();
            if (subscription.Product.ProductFamily.Handle == _family)
                results.Add(ToDetails(subscription, customerId));
        }
        return new SubscriptionList(results);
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
                    CustomerId = customerId, ProductHandle = handle, Reference = reference,
                    PaymentCollectionMethod = CollectionMethod.Remittance
                }
            }
        }, WriteOptions, ct);
        var subscription = response?.Subscription;
        if (subscription?.Product?.Handle != handle || subscription.Product.ProductFamily?.Handle != _family)
            throw BillingException.InvalidResponse();

        return ToDetails(subscription, customerId);
    }

    private static SubscriptionDetails ToDetails(Subscription subscription, int customerId)
    {
        if (subscription.Customer?.Id != customerId || subscription.Id is not > 0
            || subscription.Product == null || string.IsNullOrWhiteSpace(subscription.State?.Value))
            throw BillingException.InvalidResponse();

        return new SubscriptionDetails(subscription.Id.Value,
            ToPlan(subscription.Product, subscription.ProductPriceInCents), subscription.Currency,
            subscription.State.Value, subscription.NextAssessmentAt);
    }

    private static Plan ToPlan(Product product, long? subscribedPrice = null)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name)
            || product.Interval is not > 0 || string.IsNullOrWhiteSpace(product.IntervalUnit?.Value))
            throw BillingException.InvalidResponse();

        return new Plan(product.Handle, product.Name,
            subscribedPrice ?? product.PriceInCents ?? throw BillingException.InvalidResponse(),
            product.Interval.Value, product.IntervalUnit.Value);
    }
}
