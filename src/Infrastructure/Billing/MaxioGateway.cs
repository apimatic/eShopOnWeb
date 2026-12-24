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
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class MaxioGateway(MaxioAdvancedBillingClient client, BillingSite site, ILogger<MaxioGateway> logger)
{
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    public async Task<PlanCatalog> ListOfferedAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var plans = new List<SubscriptionPlan>();
        var seen = new HashSet<string>();
        for (var page = 1; page <= 50; page++)
        {
            var items = await client.Products.ListProducts(new()
            {
                Page = page, PerPage = pageSize, IncludeArchived = false
            }, cancellationToken: ct);
            if (items.Count == 0) return new(plans, false);

            var before = seen.Count;
            foreach (var item in items)
            {
                var p = item?.Product ?? throw InvalidResponse();
                if (string.IsNullOrWhiteSpace(p.Handle)) continue;
                if (!seen.Add(p.Handle)) return Truncated(plans);
                if (p.ProductFamily?.Handle != site.Family || p.ProductFamily.ArchivedAt != null ||
                    p.ArchivedAt != null || p.RequireCreditCard != false || string.IsNullOrWhiteSpace(p.Name) ||
                    p.PriceInCents is not >= 0 || p.Interval is not > 0 || p.IntervalUnit?.IsKnownValue() != true)
                    continue;
                plans.Add(new(p.Handle, p.Name, p.PriceInCents.Value, p.Interval.Value, p.IntervalUnit.Value));
            }
            if (items.Count < pageSize) return new(plans, false);
            if (before == seen.Count) break;
        }
        return Truncated(plans);
    }

    private PlanCatalog Truncated(List<SubscriptionPlan> plans)
    {
        logger.LogWarning("Billing catalog did not establish a complete set of offers");
        return new(plans, true);
    }

    public async Task<int?> LookupCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var result = await client.Customers.ReadCustomerByReference(new() { Reference = reference }, cancellationToken: ct);
            return RequireOwnedCustomer(result.Customer, reference);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<int> CreateCustomerAsync(Shopper shopper, string reference, CancellationToken ct)
    {
        var response = await client.Customers.CreateCustomer(new()
        {
            Body = new()
            {
                Customer = new()
                {
                    Reference = reference, Email = shopper.Email,
                    FirstName = shopper.FirstName!, LastName = shopper.LastName!
                }
            }
        }, NoRetry, ct);
        return RequireOwnedCustomer(response.Customer, reference);
    }

    private static int RequireOwnedCustomer(Customer? customer, string reference)
    {
        if (customer?.Id is not > 0 || string.IsNullOrEmpty(customer.Reference)) throw InvalidResponse();
        if (customer.Reference != reference) throw new BillingException(BillingFailure.OwnershipConflict);
        return customer.Id.Value;
    }

    public async Task<SubscriptionDetails> CreateSubscriptionAsync(BillingClaim claim, CancellationToken ct)
    {
        var response = await client.Subscriptions.CreateSubscription(new()
        {
            Body = new()
            {
                Subscription = new()
                {
                    CustomerId = claim.CustomerId, ProductHandle = claim.ProductHandle, Reference = claim.Reference,
                    // Bill by invoice rather than attempting to charge a nonexistent card at signup.
                    PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance
                }
            }
        }, NoRetry, ct);
        return RequireEnrollment(response.Subscription, claim);
    }

    public async Task<SubscriptionDetails?> FindEnrollmentAsync(BillingClaim claim, bool reconcile, CancellationToken ct)
    {
        if (reconcile)
        {
            try
            {
                var result = await client.Subscriptions.FindSubscription(new() { Reference = claim.Reference }, cancellationToken: ct);
                return RequireEnrollment(result.Subscription, claim);
            }
            catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
            {
                // Check the customer's list as well before deciding the write is still pending.
            }
        }

        var subscriptions = await ListOwnedAsync(claim.CustomerId!.Value, claim.CustomerReference, ct);
        var matches = subscriptions.Where(s => s.Product?.Handle == claim.ProductHandle &&
            (!reconcile || s.Reference == claim.Reference)).ToList();
        if (matches.Count > 1) throw new BillingException(BillingFailure.OwnershipConflict);
        return matches.Count == 0 ? null : Project(matches[0]);
    }

    public async Task<List<Subscription>> ListOwnedAsync(int customerId, string reference, CancellationToken ct)
    {
        var rows = await client.Customers.ListCustomerSubscriptions(new() { CustomerId = customerId }, cancellationToken: ct);
        var result = new List<Subscription>();
        foreach (var row in rows)
        {
            var s = row?.Subscription ?? throw InvalidResponse();
            if (RequireOwnedCustomer(s.Customer, reference) != customerId)
                throw new BillingException(BillingFailure.OwnershipConflict);
            if (s.Product == null) continue; // Productless subscriptions are not plans.
            if (string.IsNullOrWhiteSpace(s.Product.ProductFamily?.Handle)) throw InvalidResponse();
            if (s.Product.ProductFamily.Handle == site.Family) result.Add(s);
        }
        return result;
    }

    private static SubscriptionDetails RequireEnrollment(Subscription? s, BillingClaim claim)
    {
        if (s == null || string.IsNullOrEmpty(s.Reference)) throw InvalidResponse();
        if (RequireOwnedCustomer(s.Customer, claim.CustomerReference) != claim.CustomerId ||
            s.Reference != claim.Reference || s.Product?.Handle != claim.ProductHandle ||
            s.Product?.ProductFamily?.Handle != claim.Family)
            throw new BillingException(BillingFailure.OwnershipConflict);
        return Project(s);
    }

    public static SubscriptionDetails Project(Subscription s)
    {
        var p = s.Product;
        if (s.Id is not > 0 || p == null || string.IsNullOrWhiteSpace(p.Handle) || string.IsNullOrWhiteSpace(p.Name) ||
            p.Interval is not > 0 || p.IntervalUnit == null || s.ProductPriceInCents is not >= 0 ||
            string.IsNullOrWhiteSpace(s.State?.Value)) throw InvalidResponse();
        return new(s.Id.Value, p.Handle, p.Name, s.ProductPriceInCents.Value, s.Currency,
            p.Interval.Value, p.IntervalUnit.Value, s.State.Value, s.NextAssessmentAt);
    }

    private static BillingException InvalidResponse() => new(BillingFailure.InvalidResponse);
}
