using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionBilling(MaxioClient maxio, IOptions<MaxioOptions> options)
{
    public const string Policy = "SubscriptionBilling";

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken ct)
    {
        var site = await maxio.ReadSiteAsync(ct);
        return (await GetAvailableProductsAsync(ct))
            .Select(product => ToPlan(product, product.PriceInCents, site.Currency)).ToArray();
    }

    public async Task<(ShopperSubscription Subscription, bool Created)?> SubscribeAsync(
        string userId, string email, string handle, CancellationToken ct)
    {
        var product = (await GetAvailableProductsAsync(ct)).FirstOrDefault(p => p.Handle == handle);
        if (product is null) return null;

        var accountReference = CustomerReference(userId);
        var subscriptionReference = "eshop-sub-" + Digest($"{accountReference}\n{handle}");
        var customer = await EnsureCustomerAsync(accountReference, email, ct);
        var existing = await maxio.FindSubscriptionAsync(subscriptionReference, ct);
        if (existing is not null) return (Confirm(existing), false);

        var site = await maxio.ReadSiteAsync(ct);
        var collectionMethod = site.RelationshipInvoicingEnabled switch
        {
            true => "remittance",
            false => "invoice",
            null => throw InvalidResponse()
        };

        try
        {
            var created = await maxio.CreateSubscriptionAsync(subscriptionReference, handle, customer.Id, collectionMethod, ct);
            return (Confirm(created), true);
        }
        catch (MaxioException e) when (MayNeedReconciliation(e))
        {
            var recovered = await ReconcileAsync(token => maxio.FindSubscriptionAsync(subscriptionReference, token), ct);
            if (recovered is not null) return (Confirm(recovered), false);
            throw;
        }

        ShopperSubscription Confirm(MaxioSubscription subscription) =>
            subscription.Reference == subscriptionReference && subscription.Customer?.Id == customer.Id &&
            subscription.Product?.Handle == handle ? ToSubscription(subscription) : throw InvalidResponse();
    }

    public async Task<IReadOnlyList<ShopperSubscription>> GetSubscriptionsAsync(string userId, CancellationToken ct)
    {
        var reference = CustomerReference(userId);
        var customer = await maxio.FindCustomerAsync(reference, ct);
        if (customer is null) return Array.Empty<ShopperSubscription>();
        ValidateCustomer(customer, reference);

        var subscriptions = await maxio.ListSubscriptionsAsync(customer.Id, ct);
        return subscriptions.Select(subscription => subscription.Customer?.Id == customer.Id
            ? ToSubscription(subscription) : throw InvalidResponse()).ToArray();
    }

    private async Task<MaxioProduct[]> GetAvailableProductsAsync(CancellationToken ct) =>
        (await maxio.ListProductsAsync(ct)).Where(product => product.ArchivedAt is null &&
            product.RequireCreditCard is false && !string.IsNullOrWhiteSpace(product.Handle) &&
            product.ProductFamily?.Handle == options.Value.ProductFamilyHandle).ToArray();

    private async Task<MaxioCustomer> EnsureCustomerAsync(string reference, string email, CancellationToken ct)
    {
        var customer = await maxio.FindCustomerAsync(reference, ct);
        if (customer is null)
        {
            try
            {
                customer = await maxio.CreateCustomerAsync(reference, email, ct);
            }
            catch (MaxioException e) when (MayNeedReconciliation(e))
            {
                customer = await ReconcileAsync(token => maxio.FindCustomerAsync(reference, token), ct);
                if (customer is null) throw;
            }
        }
        ValidateCustomer(customer, reference);
        return customer;
    }

    private static void ValidateCustomer(MaxioCustomer customer, string reference)
    {
        if (customer.Id <= 0 || !string.Equals(customer.Reference, reference, StringComparison.OrdinalIgnoreCase))
            throw InvalidResponse();
    }

    private static SubscriptionPlan ToPlan(MaxioProduct product, long? priceInCents, string? currency)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            priceInCents is null or < 0 || string.IsNullOrWhiteSpace(currency) ||
            product.Interval is null or <= 0 || string.IsNullOrWhiteSpace(product.IntervalUnit))
            throw InvalidResponse();

        return new SubscriptionPlan(product.Handle, product.Name, product.Description, priceInCents.Value,
            currency, product.Interval.Value, product.IntervalUnit);
    }

    private static ShopperSubscription ToSubscription(MaxioSubscription subscription)
    {
        if (subscription.Id <= 0 || string.IsNullOrWhiteSpace(subscription.State)) throw InvalidResponse();
        return new ShopperSubscription(subscription.Id, subscription.Product is { } product
            ? ToPlan(product, subscription.ProductPriceInCents, subscription.Currency) : null,
            subscription.State, subscription.NextAssessmentAt);
    }

    private static string CustomerReference(string userId) => "eshop-customer-" + Digest(userId);

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static bool MayNeedReconciliation(MaxioException error) => error.Failure is MaxioFailure.Conflict or
        MaxioFailure.Rejected or MaxioFailure.Timeout or MaxioFailure.Unavailable or MaxioFailure.InvalidResponse;

    private static async Task<T?> ReconcileAsync<T>(Func<CancellationToken, Task<T?>> find, CancellationToken ct) where T : class
    {
        // A duplicate means Maxio received another request, not that it already committed it.
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (attempt > 0) await Task.Delay(100 << (attempt - 1), ct);
            if (await find(ct) is { } result) return result;
        }
        return null;
    }

    private static MaxioException InvalidResponse() => new(MaxioFailure.InvalidResponse);
}
