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
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class MaxioAccounts(MaxioAdvancedBillingClient client)
{
    private static readonly RequestOptions SingleAttempt = new() { MaxRetries = 0 };

    public async Task<int?> CustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var result = await client.Customers.ReadCustomerByReference(new() { Reference = reference }, cancellationToken: ct);
            return CustomerId(result.Customer, reference);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<int> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var result = await client.Customers.CreateCustomer(new()
        {
            Body = new()
            {
                Customer = new()
                {
                    Reference = reference, Email = email,
                    FirstName = "eShop", LastName = "Shopper"
                }
            }
        }, SingleAttempt, ct);
        return CustomerId(result.Customer, reference);
    }

    private static int CustomerId(Customer? customer, string reference)
    {
        if (customer?.Id is not > 0) throw new BillingException(BillingError.InvalidResponse);
        if (customer.Reference != reference) throw new BillingException(BillingError.Conflict);
        return customer.Id.Value;
    }

    public async Task<IReadOnlyList<Subscription>> ListAsync(int customerId, string customerRef, CancellationToken ct)
    {
        var rows = await client.Customers.ListCustomerSubscriptions(new() { CustomerId = customerId }, cancellationToken: ct);
        return rows.Select(row => Owned(row?.Subscription, customerId, customerRef)).ToArray();
    }

    public async Task<SubscriptionSummary?> FindAsync(BillingClaim claim, CancellationToken ct)
    {
        var customerId = claim.CustomerId!.Value;
        Subscription? found = null;
        try
        {
            var result = await client.Subscriptions.FindSubscription(new() { Reference = claim.Reference }, cancellationToken: ct);
            found = VerifyPlan(result.Subscription, claim);
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.Error.TryGetNoContent(out _))
        {
            // The customer may already have this product under another reference.
        }

        var subscriptions = await ListAsync(customerId, claim.CustomerReference, ct);
        var matches = subscriptions.Where(s => s.Product?.Handle == claim.ProductHandle || s.Reference == claim.Reference).ToList();
        if (matches.Count > 1 || (found != null && matches.SingleOrDefault()?.Id != found.Id))
            throw new BillingException(BillingError.Conflict);
        if (matches.Count == 0) return null;
        var match = VerifyPlan(matches[0], claim, requireReference: false);
        // A racing read can see the new subscription before assessment completes.
        if (match.State == SubscriptionState.Pending && match.NextAssessmentAt == null)
        {
            await Task.Delay(750, ct);
            var refreshed = await ListAsync(customerId, claim.CustomerReference, ct);
            match = VerifyPlan(refreshed.SingleOrDefault(s => s.Id == match.Id), claim, requireReference: false);
        }
        return Summary(match);
    }

    public async Task<SubscriptionSummary> CreateSubscriptionAsync(BillingClaim claim, CollectionMethod collection, CancellationToken ct)
    {
        var result = await client.Subscriptions.CreateSubscription(new()
        {
            Body = new()
            {
                Subscription = new()
                {
                    ProductHandle = claim.ProductHandle, CustomerId = claim.CustomerId,
                    Reference = claim.Reference, PaymentCollectionMethod = collection
                }
            }
        }, SingleAttempt, ct);
        return Summary(VerifyPlan(result.Subscription, claim));
    }

    private static Subscription VerifyPlan(Subscription? subscription, BillingClaim claim, bool requireReference = true)
    {
        var s = Owned(subscription, claim.CustomerId!.Value, claim.CustomerReference);
        if ((requireReference && s.Reference != claim.Reference) || s.Product?.Handle != claim.ProductHandle ||
            s.Product.ProductFamily?.Handle != claim.FamilyHandle)
            throw new BillingException(BillingError.Conflict);
        if (string.IsNullOrWhiteSpace(s.Product.Name) || s.Product.Interval is not > 0 || s.Product.IntervalUnit == null)
            throw new BillingException(BillingError.InvalidResponse);
        return s;
    }

    private static Subscription Owned(Subscription? s, int customerId, string reference)
    {
        if (s?.Id is not > 0) throw new BillingException(BillingError.InvalidResponse);
        if (CustomerId(s.Customer, reference) != customerId) throw new BillingException(BillingError.Conflict);
        return s;
    }

    public static SubscriptionSummary Summary(Subscription s)
    {
        if (s.ProductPriceInCents is not >= 0 || string.IsNullOrWhiteSpace(s.Currency) || string.IsNullOrWhiteSpace(s.State?.Value))
            throw new BillingException(BillingError.InvalidResponse);
        return new(s.Id!.Value, s.Product?.Handle, s.Product?.Name, s.ProductPriceInCents.Value, s.Currency,
            s.Product?.Interval, s.Product?.IntervalUnit?.Value, s.State.Value, s.NextAssessmentAt);
    }
}
