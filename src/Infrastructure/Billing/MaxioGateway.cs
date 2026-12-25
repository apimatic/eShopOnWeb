using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class MaxioGateway(MaxioAdvancedBillingClient client, BillingSite site, ILogger<MaxioGateway> logger)
{
    private static readonly RequestOptions NoRetries = new() { MaxRetries = 0 };

    public async Task<PlanCatalog> ListOfferedAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var plans = new List<SubscriptionPlan>();
        var handles = new HashSet<string>(StringComparer.Ordinal);
        for (int page = 1; page <= 50; page++)
        {
            IReadOnlyList<ProductResponse> rows;
            try
            {
                rows = await client.Products.ListProducts(new() { Page = page, PerPage = pageSize, IncludeArchived = false }, cancellationToken: ct);
            }
            catch (Exception ex) when (page > 1 && ex is SdkTimeoutException or OperationCanceledException)
            {
                break;
            }

            if (rows.Count == 0) return new(plans, false);
            foreach (var row in rows)
            {
                var p = row?.Product ?? throw InvalidResponse();
                if (string.IsNullOrWhiteSpace(p.Handle)) continue;
                if (!handles.Add(p.Handle))
                {
                    logger.LogWarning("Billing catalog returned a repeated handle");
                    return new(plans, true);
                }
                if (p.ProductFamily?.Handle == site.Family && p.ArchivedAt == null && p.RequireCreditCard == false &&
                    !string.IsNullOrWhiteSpace(p.Name) && p.PriceInCents is >= 0 && p.Interval is > 0 && p.IntervalUnit?.IsKnownValue() == true)
                {
                    plans.Add(new(p.Handle, p.Name, p.PriceInCents.Value, p.Interval.Value, p.IntervalUnit.Value));
                }
            }
        }
        logger.LogWarning("Billing plan enumeration stopped before completion");
        return new(plans, true);
    }

    public async Task<int?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await client.Customers.ReadCustomerByReference(new() { Reference = reference }, cancellationToken: ct);
            return RequireCustomer(response.Customer, reference);
        }
        catch (ApiException<RawError> ex) when ((int)ex.StatusCode == 404)
        {
            return null;
        }
    }

    public async Task<int> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        // Identity has no given/family name. Use a non-personal billing label rather
        // than inventing a legal name from the email address or trusting caller data.
        var response = await client.Customers.CreateCustomer(new()
        {
            Body = new() { Customer = new() { Reference = reference, Email = email, FirstName = "eShop", LastName = "Shopper" } }
        }, NoRetries, ct);
        return RequireCustomer(response.Customer, reference);
    }

    private static int RequireCustomer(Customer customer, string reference)
    {
        if (customer?.Id is not > 0 || string.IsNullOrEmpty(customer.Reference)) throw InvalidResponse();
        if (customer.Reference != reference) throw new BillingException(BillingFailure.Conflict);
        return customer.Id.Value;
    }

    public async Task<SubscriptionDetails?> FindSubscriptionAsync(BillingClaim claim, CancellationToken ct)
    {
        try
        {
            var response = await client.Subscriptions.FindSubscription(new() { Reference = claim.Reference }, cancellationToken: ct);
            return RequireSubscription(response.Subscription, claim);
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
        {
            return null;
        }
    }

    public async Task<SubscriptionDetails> CreateSubscriptionAsync(BillingClaim claim, CancellationToken ct)
    {
        var response = await client.Subscriptions.CreateSubscription(new()
        {
            Body = new()
            {
                Subscription = new()
                {
                    ProductHandle = claim.ProductHandle, CustomerId = claim.CustomerId, Reference = claim.Reference,
                    PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance
                }
            }
        }, NoRetries, ct);
        return RequireSubscription(response.Subscription, claim);
    }

    private SubscriptionDetails RequireSubscription(Subscription? subscription, BillingClaim claim)
    {
        if (subscription?.Reference == null || subscription.Customer?.Id == null || subscription.Product?.Handle == null)
            throw InvalidResponse();
        if (subscription.Reference != claim.Reference || subscription.Customer.Id != claim.CustomerId ||
            subscription.Product.Handle != claim.ProductHandle || subscription.Product.ProductFamily?.Handle != site.Family)
            throw new BillingException(BillingFailure.Conflict);
        return Project(subscription) ?? throw InvalidResponse();
    }

    public async Task<SubscriptionAccount> ListSubscriptionsAsync(int customerId, bool pending, CancellationToken ct)
    {
        var rows = await client.Customers.ListCustomerSubscriptions(new() { CustomerId = customerId }, cancellationToken: ct);
        var subscriptions = new List<SubscriptionDetails>();
        var partial = false;
        foreach (var row in rows)
        {
            var s = row?.Subscription;
            if (s?.Customer?.Id != customerId || s.Product?.ProductFamily?.Handle == null) partial = true;
            else if (s.Product.ProductFamily.Handle != site.Family) continue;
            else if (Project(s) is { } details) subscriptions.Add(details);
            else partial = true;
        }
        return new(subscriptions, pending, partial);
    }

    private static SubscriptionDetails? Project(Subscription s)
    {
        if (s.Id is not > 0 || string.IsNullOrWhiteSpace(s.Product?.Handle) || string.IsNullOrWhiteSpace(s.Product.Name) ||
            s.ProductPriceInCents == null || string.IsNullOrWhiteSpace(s.State?.Value)) return null;
        return new(s.Id.Value, s.Product.Handle, s.Product.Name, s.ProductPriceInCents.Value, s.Currency,
            s.State.Value, s.NextAssessmentAt, s.CurrentPeriodEndsAt);
    }

    private static BillingException InvalidResponse() => new(BillingFailure.InvalidResponse);
}
