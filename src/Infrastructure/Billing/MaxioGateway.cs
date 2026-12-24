using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class MaxioGateway(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> options)
{
    private readonly string _family = options.Value.ProductFamilyHandle;

    private static BillingException InvalidResponse() => new(BillingFailure.InvalidResponse);

    private static SubscriptionPlan MapPlan(Product product)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            product.PriceInCents is not >= 0 || product.Interval is not > 0 || product.IntervalUnit is null)
            throw InvalidResponse();

        return new(product.Handle, product.Name, product.PriceInCents.Value, product.Interval.Value, product.IntervalUnit.Value);
    }

    public async Task<SubscriptionPlans> ListEligibleAsync(CancellationToken ct)
    {
        var plans = new List<SubscriptionPlan>();
        var pages = new HashSet<string>();
        for (int page = 1; page <= 20; page++)
        {
            var results = await client.Products.ListProducts(new ListProductsRequest
            {
                Page = page, PerPage = 200, IncludeArchived = false
            }, cancellationToken: ct);
            if (results.Count == 0) return new(plans, false);
            if (!pages.Add(string.Join('\n', results.Select(r => r?.Product?.Handle)))) break;
            foreach (var row in results)
            {
                var p = row?.Product ?? throw InvalidResponse();
                if (p.ProductFamily?.Handle != _family || p.ProductFamily.ArchivedAt != null || p.ArchivedAt != null ||
                    p.RequireCreditCard == true || string.IsNullOrWhiteSpace(p.Handle) || p.IntervalUnit?.IsKnownValue() != true)
                    continue;
                plans.Add(MapPlan(p));
            }
        }
        return new(plans, true);
    }

    public async Task<int?> LookupCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return VerifiedCustomer(response.Customer, reference);
        }
        catch (ApiException<RawError> e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private static int VerifiedCustomer(Customer? customer, string reference) =>
        customer?.Id is > 0 && customer.Reference == reference ? customer.Id.Value : throw InvalidResponse();

    public async Task<int> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var response = await client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                // Identity has no first/last name fields. Don't infer a name from an email.
                Customer = new CreateCustomer { Reference = reference, Email = email, FirstName = "eShop", LastName = "Shopper" }
            }
        }, cancellationToken: ct);
        return VerifiedCustomer(response.Customer, reference);
    }

    public async Task<IReadOnlyList<SubscriptionInfo>> ListAsync(int id, string customerReference, CancellationToken ct)
    {
        var rows = await client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = id }, cancellationToken: ct);
        var result = new List<SubscriptionInfo>();
        foreach (var row in rows)
        {
            var subscription = row?.Subscription ?? throw InvalidResponse();
            if (subscription.Product == null || subscription.Product.ProductFamily?.Handle != _family) continue;
            result.Add(VerifiedSubscription(subscription, id, customerReference));
        }
        return result;
    }

    private SubscriptionInfo VerifiedSubscription(Subscription? s, int id, string customerReference)
    {
        if (s?.Id is not > 0 || s.Customer?.Id != id || s.Customer.Reference != customerReference ||
            s.Product?.ProductFamily?.Handle != _family || string.IsNullOrWhiteSpace(s.State?.Value))
            throw InvalidResponse();
        return new(s.Id.Value, MapPlan(s.Product), s.Currency, s.State.Value, s.NextAssessmentAt, s.CurrentPeriodEndsAt);
    }

    private SubscriptionInfo VerifyEnrollment(Subscription? s, BillingClaim claim)
    {
        if (s?.Reference != claim.Reference || s.Product?.Handle != claim.ProductHandle ||
            s.State == SubscriptionState.FailedToCreate) throw InvalidResponse();
        return VerifiedSubscription(s, claim.CustomerId!.Value, claim.CustomerReference);
    }

    public async Task<SubscriptionInfo?> LookupEnrollmentAsync(BillingClaim claim, CancellationToken ct,
        bool requireReference = true)
    {
        try
        {
            var response = await client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = claim.Reference }, cancellationToken: ct);
            return VerifyEnrollment(response.Subscription, claim);
        }
        catch (ApiException<FindSubscriptionError> e) when (e.StatusCode == HttpStatusCode.NotFound && e.Error.TryGetNoContent(out _))
        {
            // A customer may already have this plan without our application reference.
            var rows = await client.Customers.ListCustomerSubscriptions(
                new ListCustomerSubscriptionsRequest { CustomerId = claim.CustomerId!.Value }, cancellationToken: ct);
            var matches = rows.Select(r => r?.Subscription ?? throw InvalidResponse())
                .Where(s => s.Reference == claim.Reference ||
                    (s.Product?.Handle == claim.ProductHandle && s.Product.ProductFamily?.Handle == _family)).ToList();
            return matches.Count switch
            {
                0 => null,
                1 when matches[0].Reference == claim.Reference => VerifyEnrollment(matches[0], claim),
                1 when !requireReference && matches[0].State != SubscriptionState.FailedToCreate =>
                    VerifiedSubscription(matches[0], claim.CustomerId.Value, claim.CustomerReference),
                _ => throw InvalidResponse()
            };
        }
    }

    public async Task<SubscriptionInfo> CreateSubscriptionAsync(BillingClaim claim, CancellationToken ct)
    {
        var response = await client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    CustomerId = claim.CustomerId, ProductHandle = claim.ProductHandle, Reference = claim.Reference,
                    // No card is collected by this flow. Bill by invoice, not automatic charge.
                    PaymentCollectionMethod = CollectionMethod.Remittance
                }
            }
        }, cancellationToken: ct);
        return VerifyEnrollment(response.Subscription, claim);
    }
}
