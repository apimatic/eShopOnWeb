using System.Net;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class MaxioGateway(MaxioAdvancedBillingClient client, MaxioSettings settings)
{
    private static readonly RequestOptions SingleSend = new() { MaxRetries = 0 };

    public async Task<IReadOnlyList<SubscriptionPlan>> PlansAsync(CancellationToken ct)
    {
        var plans = new Dictionary<string, SubscriptionPlan>(StringComparer.Ordinal);
        var pages = new HashSet<string>();
        for (var page = 1; page <= 50; page++)
        {
            var products = await client.Products.ListProducts(new()
            {
                Page = page, PerPage = 200, IncludeArchived = false
            }, cancellationToken: ct);
            if (products.Count == 0) return plans.Values.ToArray();
            if (!pages.Add(string.Join('\n', products.Select(p => p?.Product?.Handle)))) break;

            foreach (var item in products)
            {
                var product = item?.Product ?? throw InvalidResponse();
                if (product.ProductFamily?.Handle != settings.ProductFamilyHandle ||
                    product.ProductFamily.ArchivedAt != null || product.ArchivedAt != null ||
                    product.RequireCreditCard == true || product.IntervalUnit?.IsKnownValue() != true ||
                    ToPlan(product) is not { } plan) continue;
                if (!plans.TryAdd(plan.Handle, plan)) throw InvalidResponse();
            }
        }
        throw new BillingException(BillingFailure.IncompleteCatalog);
    }

    public async Task<int?> CustomerAsync(string reference, CancellationToken ct)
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

    public async Task<int> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var response = await client.Customers.CreateCustomer(new()
        {
            Body = new()
            {
                // Identity has no name fields. Use a neutral display label, never parse names from email.
                Customer = new() { FirstName = "eShop", LastName = "Shopper", Email = email, Reference = reference }
            }
        }, SingleSend, cancellationToken: ct);
        return CustomerId(response.Customer, reference);
    }

    private static int CustomerId(Customer? customer, string reference) =>
        customer?.Reference == reference && customer.Id is > 0 ? customer.Id.Value : throw InvalidResponse();

    public async Task<ShopperSubscription> CreateSubscriptionAsync(BillingClaim claim, CancellationToken ct)
    {
        var response = await client.Subscriptions.CreateSubscription(new()
        {
            Body = new()
            {
                Subscription = new()
                {
                    CustomerId = claim.CustomerId, ProductHandle = claim.ProductHandle, Reference = claim.Reference,
                    // Invoice the balance; this flow deliberately does not collect a payment profile.
                    PaymentCollectionMethod = MaxioAdvancedBilling.Models.Enums.CollectionMethod.Remittance
                }
            }
        }, SingleSend, cancellationToken: ct);
        return Confirm(response.Subscription, claim);
    }

    public async Task<ShopperSubscription?> FindAsync(BillingClaim claim, bool reconcile, CancellationToken ct)
    {
        try
        {
            var response = await client.Subscriptions.FindSubscription(new() { Reference = claim.Reference }, cancellationToken: ct);
            return Confirm(response.Subscription, claim);
        }
        catch (ApiException<FindSubscriptionError> ex) when (ex.StatusCode == HttpStatusCode.NotFound && ex.Error.TryGetNoContent(out _))
        {
            if (!reconcile) return null;
            var list = await ListAsync(claim.CustomerId!.Value, ct);
            var matches = list.Where(s => s.Reference == claim.Reference).ToList();
            return matches.Count switch
            {
                0 => null,
                1 => Confirm(matches[0], claim),
                _ => throw InvalidResponse()
            };
        }
    }

    public async Task<IReadOnlyList<ShopperSubscription>> MineAsync(int customerId, CancellationToken ct)
    {
        var list = await ListAsync(customerId, ct);
        return list.Where(s => s.Product?.ProductFamily?.Handle == settings.ProductFamilyHandle)
            .Select(Project).ToArray();
    }

    private async Task<List<Subscription>> ListAsync(int customerId, CancellationToken ct)
    {
        var list = await client.Customers.ListCustomerSubscriptions(new() { CustomerId = customerId }, cancellationToken: ct);
        return list.Select(s => s?.Subscription?.Customer?.Id == customerId ? s.Subscription : throw InvalidResponse()).ToList();
    }

    private ShopperSubscription Confirm(Subscription? subscription, BillingClaim claim)
    {
        if (subscription?.Reference != claim.Reference || subscription.Customer?.Id != claim.CustomerId ||
            subscription.Product?.Handle != claim.ProductHandle ||
            subscription.Product?.ProductFamily?.Handle != settings.ProductFamilyHandle) throw InvalidResponse();
        return Project(subscription);
    }

    private static ShopperSubscription Project(Subscription subscription)
    {
        if (subscription.Id is not > 0 || string.IsNullOrWhiteSpace(subscription.State?.Value) ||
            ToPlan(subscription.Product) is not { } plan) throw InvalidResponse();
        return new(subscription.Id.Value, plan, subscription.Currency, subscription.State.Value,
            subscription.CurrentPeriodEndsAt, subscription.NextAssessmentAt);
    }

    private static SubscriptionPlan? ToPlan(Product? product) =>
        product is { PriceInCents: >= 0, Interval: > 0, IntervalUnit: not null } &&
        !string.IsNullOrWhiteSpace(product.Handle) && !string.IsNullOrWhiteSpace(product.Name)
            ? new(product.Handle, product.Name, product.PriceInCents.Value, product.Interval.Value, product.IntervalUnit.Value)
            : null;

    private static BillingException InvalidResponse() => new(BillingFailure.InvalidResponse);
}
