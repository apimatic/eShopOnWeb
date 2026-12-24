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

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class MaxioAccounts(MaxioAdvancedBillingClient client)
{
    private static readonly RequestOptions WriteOnce = new() { MaxRetries = 0 };

    public async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await client.Customers.ReadCustomerByReference(new() { Reference = reference }, cancellationToken: ct);
            return VerifyCustomer(response.Customer, reference);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var response = await client.Customers.CreateCustomer(new()
        {
            Body = new() { Customer = new()
            {
                FirstName = "eShop", LastName = "Shopper", Email = email, Reference = reference
            } }
        }, WriteOnce, ct);
        return VerifyCustomer(response.Customer, reference);
    }

    private static Customer VerifyCustomer(Customer? customer, string reference)
    {
        if (customer?.Id is not > 0 || string.IsNullOrEmpty(customer.Reference))
            throw new BillingException(BillingError.InvalidResponse);
        if (customer.Reference != reference) throw new BillingException(BillingError.Conflict);
        return customer;
    }

    public async Task<SubscriptionSummary> CreateSubscriptionAsync(BillingClaim claim,
        MaxioAdvancedBilling.Models.Enums.CollectionMethod collection, CancellationToken ct)
    {
        var response = await client.Subscriptions.CreateSubscription(new()
        {
            Body = new() { Subscription = new()
            {
                PaymentCollectionMethod = collection,
                CustomerId = claim.CustomerId, ProductHandle = claim.ProductHandle, Reference = claim.Reference
            } }
        }, WriteOnce, ct);
        return VerifyEnrollment(response.Subscription, claim);
    }

    public async Task<SubscriptionSummary?> FindEnrollmentAsync(BillingClaim claim, CancellationToken ct)
    {
        SubscriptionSummary? found = null;
        try
        {
            var result = await client.Subscriptions.FindSubscription(new() { Reference = claim.Reference }, cancellationToken: ct);
            found = VerifyEnrollment(result.Subscription, claim);
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound && ex.Error.TryGetNoContent(out _))
        {
            // Also check for a pre-existing enrollment without an eShop reference.
        }

        var holdings = await ListAsync(claim.CustomerId!.Value, claim.CustomerReference, claim.Family!, ct);
        var matches = holdings.Where(x => x.Plan.Handle == claim.ProductHandle).ToList();
        if (matches.Count > 1 || found != null && matches.Count == 1 && found.Id != matches[0].Id)
            throw new BillingException(BillingError.Conflict);
        return found ?? matches.SingleOrDefault();
    }

    public async Task<IReadOnlyList<SubscriptionSummary>> ListAsync(int id, string reference, string family, CancellationToken ct)
    {
        var results = await client.Customers.ListCustomerSubscriptions(new() { CustomerId = id }, cancellationToken: ct);
        var summaries = new List<SubscriptionSummary>();
        foreach (var item in results)
        {
            var subscription = item?.Subscription ?? throw new BillingException(BillingError.InvalidResponse);
            if (subscription.Product == null) continue;
            if (string.IsNullOrEmpty(subscription.Product.ProductFamily?.Handle)) throw new BillingException(BillingError.InvalidResponse);
            if (subscription.Product.ProductFamily.Handle == family)
                summaries.Add(Project(subscription, id, reference));
        }
        return summaries;
    }

    private static SubscriptionSummary VerifyEnrollment(Subscription? subscription, BillingClaim claim)
    {
        if (subscription?.Product == null || string.IsNullOrEmpty(subscription.Reference))
            throw new BillingException(BillingError.InvalidResponse);
        if (subscription.Reference != claim.Reference || subscription.Product.Handle != claim.ProductHandle
            || subscription.Product.ProductFamily?.Handle != claim.Family) throw new BillingException(BillingError.Conflict);
        return Project(subscription, claim.CustomerId!.Value, claim.CustomerReference);
    }

    private static SubscriptionSummary Project(Subscription subscription, int id, string reference)
    {
        if (VerifyCustomer(subscription.Customer, reference).Id != id) throw new BillingException(BillingError.Conflict);
        if (subscription.Id is not > 0 || string.IsNullOrWhiteSpace(subscription.State?.Value))
            throw new BillingException(BillingError.InvalidResponse);
        var plan = PlanCatalog.Project(subscription.Product!, subscription.ProductPriceInCents, subscription.Currency);
        return new(subscription.Id.Value, plan, subscription.State.Value, subscription.NextAssessmentAt);
    }
}
