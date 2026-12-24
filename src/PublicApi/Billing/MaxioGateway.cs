using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public record Plan(string Handle, string Name, long PriceInCents, int Interval, string IntervalUnit);
public record Enrollment(int Id, Plan Plan, string State, DateTimeOffset? NextBillingDate, string? Currency);
internal record CustomerLink(int Id);
internal sealed class InvalidBillingResponse : Exception;

internal sealed class MaxioGateway(MaxioAdvancedBillingClient client, MaxioSettings settings)
{
    public async Task<List<Plan>> PlansAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var plans = new List<Plan>();
        for (var page = 1; page <= 50; page++)
        {
            var products = await client.Products.ListProducts(new()
            {
                Page = page, PerPage = pageSize, IncludeArchived = false
            }, cancellationToken: ct);
            foreach (var item in products)
            {
                var product = item?.Product ?? throw new InvalidBillingResponse();
                if (product.ArchivedAt == null && product.ProductFamily?.Handle == settings.ProductFamilyHandle &&
                    !string.IsNullOrWhiteSpace(product.Handle))
                    plans.Add(ToPlan(product));
            }
            if (products.Count < pageSize) return plans;
        }
        // An incomplete catalog must never authorize a purchase.
        throw new InvalidBillingResponse();
    }

    public async Task<CustomerLink?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var result = await client.Customers.ReadCustomerByReference(new() { Reference = reference }, cancellationToken: ct);
            return ToCustomer(result.Customer, reference);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<CustomerLink> CreateCustomerAsync(ApplicationUser user, string reference, CancellationToken ct)
    {
        // The Identity profile has email but no required given/family name fields.
        var result = await client.Customers.CreateCustomer(new()
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    FirstName = "eShop", LastName = "Shopper", Email = user.Email!, Reference = reference
                }
            }
        }, cancellationToken: ct);
        return ToCustomer(result.Customer, reference);
    }

    public async Task<Enrollment?> FindSubscriptionAsync(int customerId, string handle, string reference, CancellationToken ct)
    {
        try
        {
            var result = await client.Subscriptions.FindSubscription(new() { Reference = reference }, cancellationToken: ct);
            return ToEnrollment(result.Subscription, customerId, handle, reference);
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
        {
            return null;
        }
    }

    public async Task<Enrollment> CreateSubscriptionAsync(int customerId, string handle, string reference, CancellationToken ct)
    {
        var result = await client.Subscriptions.CreateSubscription(new()
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    CustomerId = customerId, ProductHandle = handle, Reference = reference,
                    PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance
                }
            }
        }, cancellationToken: ct);
        return ToEnrollment(result.Subscription, customerId, handle, reference);
    }

    public async Task<List<Enrollment>> ListSubscriptionsAsync(int customerId, CancellationToken ct)
    {
        var results = await client.Customers.ListCustomerSubscriptions(new() { CustomerId = customerId }, cancellationToken: ct);
        var subscriptions = new List<Enrollment>();
        foreach (var item in results)
        {
            var subscription = item?.Subscription ?? throw new InvalidBillingResponse();
            if (subscription.Product?.ProductFamily?.Handle == settings.ProductFamilyHandle)
                subscriptions.Add(ToEnrollment(subscription, customerId));
        }
        return subscriptions;
    }

    private static CustomerLink ToCustomer(Customer? customer, string reference) =>
        customer?.Reference == reference && customer.Id is > 0
            ? new(customer.Id.Value) : throw new InvalidBillingResponse();

    private static Plan ToPlan(Product product)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            product.PriceInCents is not >= 0 || product.Interval is not > 0 || product.IntervalUnit == null)
            throw new InvalidBillingResponse();
        return new(product.Handle, product.Name, product.PriceInCents.Value, product.Interval.Value, product.IntervalUnit.Value);
    }

    private static Enrollment ToEnrollment(Subscription? subscription, int customerId, string? handle = null, string? reference = null)
    {
        if (subscription?.Id is not > 0 || subscription.Customer?.Id != customerId ||
            subscription.Product == null || subscription.State == null ||
            (reference != null && (subscription.Reference != reference || subscription.Product.Handle != handle)))
            throw new InvalidBillingResponse();
        return new(subscription.Id.Value, ToPlan(subscription.Product), subscription.State.Value,
            subscription.NextAssessmentAt, subscription.Currency);
    }
}
