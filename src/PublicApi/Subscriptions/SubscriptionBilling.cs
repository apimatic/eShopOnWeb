using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionBilling
{
    private readonly MaxioClient _maxio;

    internal SubscriptionBilling(MaxioClient maxio) => _maxio = maxio;

    public async Task<SubscriptionPlanList> ListPlansAsync(CancellationToken ct)
    {
        var site = await _maxio.ReadSiteAsync(ct);
        if (string.IsNullOrWhiteSpace(site.Currency))
        {
            throw MaxioException.InvalidResponse();
        }

        var plans = new List<SubscriptionPlan>();
        await foreach (var product in _maxio.ListFamilyProductsAsync(ct))
        {
            if (CanSubscribe(product))
            {
                plans.Add(new SubscriptionPlan(product.Handle!, product.Name, product.Description, product.PriceInCents,
                    site.Currency, product.Interval, product.IntervalUnit));
            }
        }

        return new SubscriptionPlanList(plans);
    }

    // Maxio enforces unique references. The same identity and plan always use the same reference,
    // including when a previous request committed in Maxio but its response was lost.
    internal async Task<(ShopperSubscription? Subscription, bool Created)> SubscribeAsync(
        ApplicationUser user, SubscribeRequest request, CancellationToken ct)
    {
        var planHandle = request.PlanHandle.Trim();
        var customerReference = CustomerReference(user);
        var subscriptionReference = Reference("subscription", $"{customerReference}:{planHandle}");
        var customer = await FindCustomerAsync(customerReference, ct);
        if (customer is not null)
        {
            var existing = await _maxio.FindSubscriptionAsync(subscriptionReference, ct);
            if (existing is not null)
            {
                return (await ConfirmEnrollmentAsync(existing, customer.Id, subscriptionReference, ct), false);
            }
        }

        if (!await IsAvailableAsync(planHandle, ct))
        {
            return (null, false);
        }

        var site = await _maxio.ReadSiteAsync(ct);
        customer ??= await CreateCustomerAsync(customerReference, user.Email!, request, ct);
        var enrollment = new MaxioCreateSubscription(
            subscriptionReference, customer.Id, planHandle, site.RelationshipInvoicingEnabled ? "remittance" : "invoice");

        MaxioSubscription subscription;
        var created = true;
        try
        {
            subscription = await _maxio.CreateSubscriptionAsync(enrollment, ct);
        }
        catch (MaxioException ex) when (ex.CanReconcile)
        {
            var existing = await _maxio.FindSubscriptionAsync(subscriptionReference, ct);
            if (existing is null)
            {
                throw;
            }

            subscription = existing;
            created = false;
        }

        return (await ConfirmEnrollmentAsync(subscription, customer.Id, subscriptionReference, ct), created);
    }

    internal async Task<ShopperSubscriptionList> ListSubscriptionsAsync(ApplicationUser user, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(CustomerReference(user), ct);
        if (customer is null)
        {
            return new ShopperSubscriptionList(Array.Empty<ShopperSubscription>());
        }

        var items = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, ct);
        var subscriptions = new List<ShopperSubscription>(items.Length);
        foreach (var item in items)
        {
            subscriptions.Add(ToShopperSubscription(item?.Subscription, customer.Id));
        }

        return new ShopperSubscriptionList(subscriptions);
    }

    private async Task<bool> IsAvailableAsync(string planHandle, CancellationToken ct)
    {
        await foreach (var product in _maxio.ListFamilyProductsAsync(ct))
        {
            if (product.Handle == planHandle && CanSubscribe(product))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<ShopperSubscription> ConfirmEnrollmentAsync(
        MaxioSubscription subscription, long customerId, string reference, CancellationToken ct)
    {
        var receipt = ToShopperSubscription(subscription, customerId, reference);
        // A racing signup can be visible by reference while Maxio is still creating it.
        for (var attempt = 1; receipt.State == "pending" && attempt <= 4; attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), ct);
            var current = await _maxio.FindSubscriptionAsync(reference, ct);
            if (current is not null)
            {
                receipt = ToShopperSubscription(current, customerId, reference);
            }
        }

        return receipt;
    }

    private async Task<MaxioCustomer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var customer = await _maxio.FindCustomerAsync(reference, ct);
        return customer is null ? null : VerifyCustomer(customer, reference);
    }

    private async Task<MaxioCustomer> CreateCustomerAsync(string reference, string email, SubscribeRequest request, CancellationToken ct)
    {
        // Identity's account model has email but no billing name.
        var customer = new MaxioCreateCustomer(reference, BillingName(request.FirstName, "eShop"),
            BillingName(request.LastName, "Shopper"), email);
        try
        {
            return VerifyCustomer(await _maxio.CreateCustomerAsync(customer, ct), reference);
        }
        catch (MaxioException ex) when (ex.CanReconcile)
        {
            var existing = await FindCustomerAsync(reference, ct);
            if (existing is null)
            {
                throw;
            }

            return existing;
        }
    }

    private static bool CanSubscribe(MaxioProduct product) =>
        !product.RequireCreditCard && product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle);

    private static string BillingName(string? name, string fallback) =>
        string.IsNullOrWhiteSpace(name) ? fallback : name.Trim();

    private static string CustomerReference(ApplicationUser user) => Reference("customer", user.Id);

    private static string Reference(string kind, string input) =>
        $"eshop-{kind}-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant()}";

    private static MaxioCustomer VerifyCustomer(MaxioCustomer customer, string expectedReference) =>
        customer.Id > 0 && customer.Reference == expectedReference ? customer : throw MaxioException.InvalidResponse();

    private static ShopperSubscription ToShopperSubscription(
        MaxioSubscription? subscription, long customerId, string? expectedReference = null)
    {
        if (subscription is null || subscription.Id <= 0 || subscription.Customer?.Id != customerId ||
            (expectedReference is not null && subscription.Reference != expectedReference) ||
            string.IsNullOrWhiteSpace(subscription.Currency) || string.IsNullOrWhiteSpace(subscription.State))
        {
            throw MaxioException.InvalidResponse();
        }

        return new ShopperSubscription(subscription.Id, subscription.Product?.Handle, subscription.Product?.Name,
            subscription.Product is null ? null : subscription.ProductPriceInCents,
            subscription.Currency, subscription.State, subscription.NextAssessmentAt);
    }
}
