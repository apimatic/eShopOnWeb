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
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed record BillingCustomer(int Id);

public sealed record SubscriptionPlan(string Handle, string Name, long PriceInCents, int Interval, string IntervalUnit);
public sealed record SubscriptionDetails(int Id, string PlanHandle, string PlanName, long PriceInCents,
    string? Currency, string State, DateTimeOffset? NextBillingDate)
{
    internal string? Reference { get; init; }
}

internal sealed class BillingException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
    public static BillingException InvalidResponse() => new(502, "Billing returned incomplete or inconsistent data.");
}

internal sealed class MaxioBilling(MaxioAdvancedBillingClient client, MaxioSettings settings)
{
    public async Task<IReadOnlyList<SubscriptionPlan>> PlansAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var plans = new List<SubscriptionPlan>();
        var handles = new HashSet<string>(StringComparer.Ordinal);
        for (var page = 1; page <= 100; page++)
        {
            var products = await client.Products.ListProducts(new ListProductsRequest
            {
                Page = page, PerPage = pageSize, IncludeArchived = false
            }, cancellationToken: ct);
            foreach (var result in products)
            {
                var product = result?.Product ?? throw BillingException.InvalidResponse();
                if (product.ProductFamily?.Handle != settings.ProductFamilyHandle ||
                    product.ProductFamily.ArchivedAt != null || product.ArchivedAt != null ||
                    product.RequireCreditCard != false || product.Interval is not > 0 ||
                    product.IntervalUnit == null || string.IsNullOrWhiteSpace(product.Handle))
                    continue;

                if (product.PriceInCents is not >= 0 || string.IsNullOrWhiteSpace(product.Name) || !handles.Add(product.Handle))
                    throw BillingException.InvalidResponse();
                plans.Add(new(product.Handle, product.Name, product.PriceInCents.Value,
                    product.Interval.Value, product.IntervalUnit.Value));
            }
            if (products.Count < pageSize) return plans;
        }
        throw new BillingException(503, "The complete plan list could not be retrieved.");
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return new BillingCustomer(CustomerId(response.Customer, reference));
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<BillingCustomer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var response = await client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                // Identity has no personal names. Use a non-personal display label, not guessed names.
                Customer = new CreateCustomer
                {
                    Reference = reference, Email = email, FirstName = "eShop", LastName = "Shopper"
                }
            }
        }, cancellationToken: ct);
        return new BillingCustomer(CustomerId(response.Customer, reference));
    }

    private static int CustomerId(Customer? customer, string reference) =>
        customer?.Id is > 0 && customer.Reference == reference ? customer.Id.Value : throw BillingException.InvalidResponse();

    public async Task<IReadOnlyList<SubscriptionDetails>> ListAsync(int customerId, string reference, CancellationToken ct)
    {
        var results = await client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct);
        var subscriptions = new List<SubscriptionDetails>();
        foreach (var item in results)
        {
            var subscription = item?.Subscription ?? throw BillingException.InvalidResponse();
            if (subscription.Product?.ProductFamily?.Handle is not string family)
                throw BillingException.InvalidResponse();
            if (family == settings.ProductFamilyHandle && subscription.State != SubscriptionState.FailedToCreate)
                subscriptions.Add(Project(subscription, customerId, reference));
        }
        return subscriptions;
    }

    public async Task<SubscriptionDetails> CreateSubscriptionAsync(BillingClaim claim, CancellationToken ct)
    {
        var response = await client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    ProductHandle = claim.PlanHandle, CustomerId = claim.CustomerId, Reference = claim.Reference,
                    // Invoice the initial balance and renewals instead of trying to charge a missing card.
                    PaymentCollectionMethod = CollectionMethod.Remittance
                }
            }
        }, cancellationToken: ct);
        var subscription = response.Subscription;
        if (subscription?.Reference != claim.Reference || subscription.State == SubscriptionState.FailedToCreate || subscription.Product?.Handle != claim.PlanHandle ||
            subscription.Product?.ProductFamily?.Handle != settings.ProductFamilyHandle)
            throw BillingException.InvalidResponse();
        return Project(subscription, claim.CustomerId!.Value, claim.CustomerReference);
    }

    private static SubscriptionDetails Project(Subscription subscription, int customerId, string reference)
    {
        var product = subscription.Product;
        if (CustomerId(subscription.Customer, reference) != customerId || subscription.Id is not > 0 ||
            string.IsNullOrWhiteSpace(product?.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            subscription.ProductPriceInCents is not >= 0 || subscription.State == null)
            throw BillingException.InvalidResponse();
        return new(subscription.Id.Value, product.Handle, product.Name, subscription.ProductPriceInCents.Value,
            subscription.Currency, subscription.State.Value, subscription.NextAssessmentAt) { Reference = subscription.Reference };
    }
}
