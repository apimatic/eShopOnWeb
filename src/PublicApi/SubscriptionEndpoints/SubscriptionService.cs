using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Customers;
using MaxioAdvancedBilling.Requests.Products;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionService(
    MaxioAdvancedBillingClient client,
    UserManager<ApplicationUser> users,
    MaxioSettings settings,
    BillingClaims claims)
{
    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };

    internal async Task<IReadOnlyList<PlanDto>> ListPlansAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var plans = new List<PlanDto>();
        for (var page = 1; page <= 50; page++)
        {
            var products = await client.Products.ListProducts(new ListProductsRequest
            {
                Page = page, PerPage = pageSize, IncludeArchived = false
            }, cancellationToken: ct) ?? throw BillingProblem.InvalidResponse();

            foreach (var item in products)
            {
                var product = item?.Product ?? throw BillingProblem.InvalidResponse();
                if (product.ProductFamily?.Handle == settings.ProductFamilyHandle &&
                    product.ProductFamily.ArchivedAt == null && product.ArchivedAt == null &&
                    product.RequireCreditCard != true && !string.IsNullOrWhiteSpace(product.Handle))
                    plans.Add(Plan(product));
            }

            if (products.Count < pageSize)
                return plans;
        }
        throw new BillingProblem(502, "The complete billing catalog could not be loaded.");
    }

    internal async Task<SubscriptionDto> SubscribeAsync(ClaimsPrincipal principal, string handle, CancellationToken ct)
    {
        var user = await ShopperAsync(principal);
        if (string.IsNullOrWhiteSpace(user.Email))
            throw new BillingProblem(422, "An account email is required to subscribe.");

        var plans = await ListPlansAsync(ct);
        if (!plans.Any(plan => plan.Handle == handle))
            throw new BillingProblem(400, "Select an available plan from the catalog.");

        var customerRef = CustomerReference(user);
        var customer = await claims.CreateOnceAsync(customerRef, customerRef,
            token => LookupCustomerAsync(customerRef, token),
            token => CreateCustomerAsync(customerRef, user.Email, token),
            c => c.Id!.Value, ct);

        var subscriptionRef = "eshop-s-" + BillingClaims.Hash(customerRef + "/" + handle);
        var enrollment = await claims.CreateOnceAsync(customerRef, subscriptionRef,
            async token => (await ListAsync(customer, token)).FirstOrDefault(s => s.Plan.Handle == handle),
            token => CreateSubscriptionAsync(customer, handle, subscriptionRef, token),
            s => s.Id, ct);

        // The create response can arrive before Maxio populates the first billing dates.
        // Refresh only after recording the write so a failed read cannot release its claim.
        if (enrollment.NextBillingDate == null && enrollment.State == SubscriptionState.Active.Value)
        {
            var refreshed = await ListAsync(customer, ct);
            return refreshed.FirstOrDefault(s => s.Id == enrollment.Id) ?? enrollment;
        }
        return enrollment;
    }

    internal async Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(ClaimsPrincipal principal, CancellationToken ct)
    {
        var user = await ShopperAsync(principal);
        var customer = await LookupCustomerAsync(CustomerReference(user), ct);
        return customer == null ? [] : await ListAsync(customer, ct);
    }

    private async Task<ApplicationUser> ShopperAsync(ClaimsPrincipal principal)
    {
        var shopper = await users.GetUserAsync(principal);
        return shopper ?? throw new BillingProblem(401, "Sign in again to access billing.");
    }

    private static string CustomerReference(ApplicationUser user) => "eshop-c-" + BillingClaims.Hash(user.Id);

    private async Task<Customer?> LookupCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var response = await client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return ValidateCustomer(response?.Customer, reference);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var response = await client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                // The Identity profile has no personal name fields.
                Customer = new CreateCustomer
                {
                    FirstName = "eShop", LastName = "Shopper", Email = email, Reference = reference
                }
            }
        }, WriteOptions, ct);
        return ValidateCustomer(response?.Customer, reference);
    }

    private static Customer ValidateCustomer(Customer? customer, string reference) =>
        customer?.Id is > 0 && customer.Reference == reference ? customer : throw BillingProblem.InvalidResponse();

    private async Task<IReadOnlyList<SubscriptionResponse>> ReadSubscriptionsAsync(Customer customer, CancellationToken ct)
    {
        var results = await client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customer.Id!.Value }, cancellationToken: ct)
            ?? throw BillingProblem.InvalidResponse();

        foreach (var result in results)
        {
            var subscription = result?.Subscription ?? throw BillingProblem.InvalidResponse();
            if (subscription.Id is not > 0 || subscription.Customer?.Id != customer.Id ||
                subscription.Customer.Reference != customer.Reference)
                throw BillingProblem.InvalidResponse();
        }
        return results;
    }

    private async Task<IReadOnlyList<SubscriptionDto>> ListAsync(Customer customer, CancellationToken ct) =>
        (await ReadSubscriptionsAsync(customer, ct))
            .Select(r => r.Subscription!)
            .Where(s => s.Product?.ProductFamily?.Handle == settings.ProductFamilyHandle)
            .Select(Summary).ToList();

    private async Task<SubscriptionDto> CreateSubscriptionAsync(Customer customer, string handle, string reference, CancellationToken ct)
    {
        var response = await client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    CustomerId = customer.Id, ProductHandle = handle, Reference = reference,
                    PaymentCollectionMethod = CollectionMethod.Remittance
                }
            }
        }, WriteOptions, ct);
        var subscription = response?.Subscription;
        if (subscription?.Id is not > 0 || subscription.Reference != reference ||
            subscription.Customer?.Id != customer.Id || subscription.Customer?.Reference != customer.Reference ||
            subscription.Product?.Handle != handle || subscription.Product.ProductFamily?.Handle != settings.ProductFamilyHandle)
            throw BillingProblem.InvalidResponse();
        return Summary(subscription);
    }

    internal async Task<int?> ResolveClaimAsync(BillingClaim claim, CancellationToken ct)
    {
        var customer = await LookupCustomerAsync(claim.CustomerReference, ct);
        if (customer == null || claim.CustomerReference == claim.Reference)
            return customer?.Id;

        return (await ReadSubscriptionsAsync(customer, ct))
            .FirstOrDefault(r => r.Subscription!.Reference == claim.Reference)?.Subscription?.Id;
    }

    private static SubscriptionDto Summary(Subscription subscription) =>
        new(subscription.Id!.Value, Plan(subscription.Product!, subscription.ProductPriceInCents),
            subscription.Currency, subscription.State?.Value ?? throw BillingProblem.InvalidResponse(),
            subscription.NextAssessmentAt ??
                (subscription.State == SubscriptionState.Active ? subscription.CurrentPeriodEndsAt : null));

    private static PlanDto Plan(Product product, long? subscribedPrice = null)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            product.Interval is not > 0 || product.IntervalUnit == null)
            throw BillingProblem.InvalidResponse();

        return new PlanDto(product.Handle, product.Name,
            subscribedPrice ?? product.PriceInCents ?? throw BillingProblem.InvalidResponse(),
            product.Interval.Value, product.IntervalUnit.Value);
    }
}
