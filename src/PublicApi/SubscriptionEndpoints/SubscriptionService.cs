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
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionService(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings,
    UserManager<ApplicationUser> users, BillingWrites writes)
{
    private static readonly RequestOptions SingleAttempt = new() { MaxRetries = 0 };

    internal async Task<ApplicationUser?> ResolveAsync(ClaimsPrincipal principal)
    {
        if (users.GetUserId(principal) is { } id)
            return await users.FindByIdAsync(id);

        // Tokens issued before the ID claim was added carry only the Identity username.
        return principal.Identity?.Name is { Length: > 0 } name ? await users.FindByNameAsync(name) : null;
    }

    internal async Task<IReadOnlyList<SubscriptionPlan>> PlansAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var family = settings.Value.ProductFamilyHandle;
        var plans = new List<SubscriptionPlan>();
        for (var page = 1; page <= 100; page++)
        {
            var products = await client.ProductFamilies.ListProductsForProductFamily(
                new ListProductsForProductFamilyRequest
                {
                    ProductFamilyId = $"handle:{family}",
                    IncludeArchived = false,
                    Page = page,
                    PerPage = pageSize
                }, cancellationToken: ct) ?? throw new BillingResponseException();

            foreach (var item in products)
            {
                var product = item?.Product ?? throw new BillingResponseException();
                if (product.ArchivedAt != null || product.ProductFamily?.ArchivedAt != null ||
                    product.ProductFamily?.Handle is { } handle && handle != family ||
                    string.IsNullOrWhiteSpace(product.Handle))
                    continue;

                plans.Add(ToPlan(product));
            }
            if (products.Count < pageSize)
                return plans;
        }
        throw new BillingResponseException();
    }

    internal async Task<IReadOnlyList<ShopperSubscription>> MineAsync(ApplicationUser user, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(CustomerReference(user), ct);
        return customer == null ? [] : await ListAsync(customer.Value, ct);
    }

    internal async Task<(ShopperSubscription Value, bool Created)> SubscribeAsync(
        ApplicationUser user, string handle, CancellationToken ct)
    {
        if (!(await PlansAsync(ct)).Any(plan => plan.Handle == handle))
            throw new PlanUnavailableException();

        var customerRef = CustomerReference(user);
        var (customer, _) = await writes.EnsureAsync(user.Id, customerRef,
            () => FindCustomerAsync(customerRef, ct),
            () => CreateCustomerAsync(user, customerRef, ct), c => c.Value, ct);

        var subscriptionRef = "plan-" + BillingWrites.Digest($"{user.Id}/{handle}");
        return await writes.EnsureAsync(user.Id, subscriptionRef,
            async () => (await ListAsync(customer.Value, ct, handle, subscriptionRef)).FirstOrDefault(),
            () => CreateSubscriptionAsync(customer.Value, handle, subscriptionRef, ct), s => s.Id, ct);
    }

    private static string CustomerReference(ApplicationUser user) => $"eshop-{user.Id}";

    private sealed record CustomerId(int Value);

    private async Task<CustomerId?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        try
        {
            var result = await client.Customers.ReadCustomerByReference(
                new ReadCustomerByReferenceRequest { Reference = reference }, cancellationToken: ct);
            return VerifyCustomer(result, reference);
        }
        catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<CustomerId> CreateCustomerAsync(ApplicationUser user, string reference, CancellationToken ct)
    {
        var result = await client.Customers.CreateCustomer(new CreateCustomerOperationRequest
        {
            Body = new CreateCustomerRequest
            {
                Customer = new CreateCustomer
                {
                    Reference = reference,
                    Email = user.Email!,
                    FirstName = "eShop",
                    LastName = "Shopper"
                }
            }
        }, SingleAttempt, ct);
        return VerifyCustomer(result, reference);
    }

    private static CustomerId VerifyCustomer(CustomerResponse? result, string reference) =>
        result?.Customer is { Id: > 0 } c && c.Reference == reference
            ? new CustomerId(c.Id.Value) : throw new BillingResponseException();

    private async Task<List<ShopperSubscription>> ListAsync(int customerId, CancellationToken ct,
        string? handle = null, string? reference = null)
    {
        var results = await client.Customers.ListCustomerSubscriptions(
            new ListCustomerSubscriptionsRequest { CustomerId = customerId }, cancellationToken: ct)
            ?? throw new BillingResponseException();

        var subscriptions = new List<ShopperSubscription>();
        foreach (var item in results)
        {
            var sub = item?.Subscription ?? throw new BillingResponseException();
            if (sub.Customer?.Id != customerId)
                throw new BillingResponseException();
            if (reference != null && sub.Reference == reference && sub.Product?.Handle != handle)
                throw new BillingResponseException();
            // Include existing enrollments for the same plan even if created outside eShop.
            if (sub.Product != null && (handle == null || sub.Product.Handle == handle))
                subscriptions.Add(ToSubscription(sub, customerId));
        }
        return subscriptions;
    }

    private async Task<ShopperSubscription> CreateSubscriptionAsync(int customerId, string handle,
        string reference, CancellationToken ct)
    {
        var result = await client.Subscriptions.CreateSubscription(new CreateSubscriptionOperationRequest
        {
            Body = new CreateSubscriptionRequest
            {
                Subscription = new CreateSubscription
                {
                    CustomerId = customerId,
                    ProductHandle = handle,
                    Reference = reference,
                    PaymentCollectionMethod = CollectionMethod.Remittance
                }
            }
        }, SingleAttempt, ct);

        if (result?.Subscription is not { } sub || sub.Product?.Handle != handle || sub.Reference != reference)
            throw new BillingResponseException();
        return ToSubscription(sub, customerId);
    }

    private static ShopperSubscription ToSubscription(Subscription sub, int customerId)
    {
        if (sub.Customer?.Id != customerId || sub.Id is not > 0 || sub.State == null || sub.Product == null)
            throw new BillingResponseException();
        return new ShopperSubscription(sub.Id.Value, ToPlan(sub.Product), sub.Currency,
            sub.State.Value, sub.NextAssessmentAt);
    }

    private static SubscriptionPlan ToPlan(Product product)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            product.PriceInCents == null || product.Interval is not > 0 || product.IntervalUnit == null)
            throw new BillingResponseException();
        return new SubscriptionPlan(product.Handle, product.Name, product.PriceInCents.Value,
            product.Interval.Value, product.IntervalUnit.Value);
    }
}
