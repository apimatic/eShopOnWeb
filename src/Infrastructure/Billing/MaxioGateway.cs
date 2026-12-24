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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class MaxioGateway(MaxioAdvancedBillingClient client, MaxioSettings settings)
{
    private static readonly RequestOptions SingleSend = new() { MaxRetries = 0 };

    public async Task<int?> LookupCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var result = await client.Customers.ReadCustomerByReference(new() { Reference = reference }, cancellationToken: ct);
            return VerifyCustomer(result?.Customer, reference);
        }
        catch (ApiException<RawError> e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<int> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var result = await client.Customers.CreateCustomer(new()
        {
            Body = new() { Customer = new()
            {
                FirstName = "eShop", LastName = "Shopper", Email = email, Reference = reference
            } }
        }, SingleSend, ct);
        return VerifyCustomer(result?.Customer, reference);
    }

    private static int VerifyCustomer(Customer? customer, string reference)
    {
        if (customer?.Id is not > 0 || customer.Reference != reference)
            throw new BillingException(BillingFailure.InvalidResponse);
        return customer.Id.Value;
    }

    public async Task<SubscriptionDetails?> LookupEnrollmentAsync(BillingClaim claim, CancellationToken ct)
    {
        try
        {
            var result = await client.Subscriptions.FindSubscription(new() { Reference = claim.Reference }, cancellationToken: ct);
            return VerifyEnrollment(result?.Subscription, claim);
        }
        catch (ApiException<FindSubscriptionError> e) when (e.Error.TryGetNoContent(out _))
        {
            return null;
        }
    }

    public async Task<SubscriptionDetails> CreateEnrollmentAsync(BillingClaim claim, CancellationToken ct)
    {
        var result = await client.Subscriptions.CreateSubscription(new()
        {
            Body = new() { Subscription = new()
            {
                ProductHandle = claim.ProductHandle, CustomerId = claim.CustomerId, Reference = claim.Reference,
                // Cardless signup: invoice for remittance, not an automatic charge.
                PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance
            } }
        }, SingleSend, ct);
        return VerifyEnrollment(result?.Subscription, claim);
    }

    public async Task<SubscriptionListResponse> ListAsync(int customerId, string userId, bool pending,
        CancellationToken ct, BillingClaim? expected = null)
    {
        var results = await client.Customers.ListCustomerSubscriptions(new() { CustomerId = customerId }, cancellationToken: ct);
        var list = new List<SubscriptionDetails>();
        var incomplete = false;
        foreach (var result in results)
        {
            var sub = result?.Subscription;
            if (sub?.Product?.ProductFamily?.Handle is not { } family)
            {
                incomplete = true;
                continue;
            }
            if (family != settings.ProductFamilyHandle) continue;
            if (Project(sub, customerId, userId) is not { } details)
            {
                incomplete = true;
                continue;
            }
            if (expected != null)
            {
                if (details.Plan.Handle != expected.ProductHandle && sub.Reference != expected.Reference) continue;
                if (sub.Reference != expected.Reference || details.Plan.Handle != expected.ProductHandle || list.Count != 0)
                    throw new BillingException(BillingFailure.Conflict);
            }
            list.Add(details);
        }
        if (incomplete && expected != null) throw new BillingException(BillingFailure.InvalidResponse);
        return new(list, pending, incomplete);
    }

    private SubscriptionDetails VerifyEnrollment(Subscription? sub, BillingClaim claim)
    {
        if (sub?.Reference != claim.Reference || sub?.Product?.Handle != claim.ProductHandle ||
            sub?.Product?.ProductFamily?.Handle != settings.ProductFamilyHandle ||
            Project(sub, claim.CustomerId!.Value, claim.UserId) is not { } details)
            throw new BillingException(BillingFailure.InvalidResponse);
        return details;
    }

    private static SubscriptionDetails? Project(Subscription sub, int customerId, string userId)
    {
        if (sub.Customer?.Id != customerId ||
            sub.Customer.Reference is { } reference && reference != BillingReferences.Customer(userId) ||
            sub.Id is not > 0 || sub.State == null || sub.Product == null || PlanCatalog.Project(sub.Product) is not { } plan)
            return null;
        return new(sub.Id.Value, plan, sub.State.Value, sub.Currency, sub.NextAssessmentAt, sub.CurrentPeriodEndsAt);
    }
}
