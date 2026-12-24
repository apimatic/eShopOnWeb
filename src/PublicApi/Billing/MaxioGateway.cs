using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed record Plan(string ProductHandle, string Name, long PriceInCents, int Interval, string IntervalUnit);
public sealed record Enrollment(int Id, Plan Plan, string? Currency, string State, DateTimeOffset? NextBillingDate);

internal sealed record BillingCustomer(int Id);

internal sealed class BillingProblem(int status, string title) : Exception(title)
{
    public int Status => status;
    public static BillingProblem InvalidResponse() => new(502, "Billing returned an inconsistent response.");
}

internal sealed class MaxioGateway(MaxioAdvancedBillingClient client, MaxioSettings settings)
{
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    public async Task<IReadOnlyList<Plan>> PlansAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var plans = new List<Plan>();
        for (var page = 1; page <= 20; page++)
        {
            var products = await client.ProductFamilies.ListProductsForProductFamily(new()
            {
                ProductFamilyId = "handle:" + settings.ProductFamilyHandle,
                IncludeArchived = false, Page = page, PerPage = pageSize
            }, cancellationToken: ct);
            foreach (var item in products)
            {
                var product = item?.Product ?? throw BillingProblem.InvalidResponse();
                if (product.ArchivedAt != null || product.RequireCreditCard == true ||
                    product.ProductFamily?.Handle != settings.ProductFamilyHandle ||
                    string.IsNullOrWhiteSpace(product.Handle) || product.Interval is not > 0 ||
                    product.IntervalUnit == null) continue;
                plans.Add(ToPlan(product));
            }
            if (products.Count < pageSize) return plans;
        }
        throw new BillingProblem(503, "The complete plan catalog could not be retrieved.");
    }

    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await client.Customers.ReadCustomerByReference(new() { Reference = reference }, cancellationToken: ct);
            return CustomerId(response.Customer, reference);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<BillingCustomer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var response = await client.Customers.CreateCustomer(new()
        {
            Body = new() { Customer = new()
            {
                Reference = reference, Email = email,
                // Identity has no personal name fields. Use a non-personal display name.
                FirstName = "eShop", LastName = "Shopper"
            } }
        }, NoRetry, cancellationToken: ct);
        return CustomerId(response.Customer, reference);
    }

    public async Task<Enrollment?> FindSubscriptionAsync(BillingClaim claim, CancellationToken ct)
    {
        try
        {
            var response = await client.Subscriptions.FindSubscription(new() { Reference = claim.Reference }, cancellationToken: ct);
            return ToEnrollment(response.Subscription, claim.CustomerId!.Value, claim);
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<Enrollment> CreateSubscriptionAsync(BillingClaim claim, CancellationToken ct)
    {
        var response = await client.Subscriptions.CreateSubscription(new()
        {
            Body = new() { Subscription = new()
            {
                CustomerId = claim.CustomerId, ProductHandle = claim.ProductHandle, Reference = claim.Reference,
                // Cardless signup: invoice the balance rather than attempting an automatic charge.
                PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance
            } }
        }, NoRetry, cancellationToken: ct);
        return ToEnrollment(response.Subscription, claim.CustomerId!.Value, claim);
    }

    public async Task<IReadOnlyList<Enrollment>> ListAsync(int customerId, CancellationToken ct)
    {
        var results = new List<Enrollment>();
        var subscriptions = await client.Customers.ListCustomerSubscriptions(new() { CustomerId = customerId }, cancellationToken: ct);
        foreach (var item in subscriptions)
        {
            var subscription = item?.Subscription ?? throw BillingProblem.InvalidResponse();
            if (subscription.Product?.ProductFamily?.Handle == settings.ProductFamilyHandle)
                results.Add(ToEnrollment(subscription, customerId));
        }
        return results;
    }

    private static BillingCustomer CustomerId(Customer customer, string reference) =>
        customer?.Reference == reference && customer.Id is > 0 ? new(customer.Id.Value) : throw BillingProblem.InvalidResponse();

    private static Plan ToPlan(Product product, long? price = null)
    {
        price ??= product.PriceInCents;
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            price is not >= 0 || product.Interval is not > 0 || product.IntervalUnit == null)
            throw BillingProblem.InvalidResponse();
        return new(product.Handle, product.Name, price.Value, product.Interval.Value, product.IntervalUnit.Value);
    }

    private Enrollment ToEnrollment(Subscription? subscription, int customerId, BillingClaim? claim = null)
    {
        if (subscription?.Id is not > 0 || subscription.Customer?.Id != customerId || subscription.State == null ||
            subscription.Product?.ProductFamily?.Handle != settings.ProductFamilyHandle ||
            (claim != null && (subscription.Reference != claim.Reference || subscription.Product.Handle != claim.ProductHandle)))
            throw BillingProblem.InvalidResponse();
        return new(subscription.Id.Value, ToPlan(subscription.Product, subscription.ProductPriceInCents),
            subscription.Currency, subscription.State.Value, subscription.NextAssessmentAt);
    }
}
