using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionBilling
{
    private readonly MaxioClient _maxio;

    internal SubscriptionBilling(MaxioClient maxio) => _maxio = maxio;

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken ct)
    {
        var products = await GetAvailableProductsAsync(ct);
        if (products.Count == 0) return Array.Empty<SubscriptionPlan>();
        var site = await _maxio.ReadSiteAsync(ct);
        return products.Select(product => product.ToPlan(site?.Site?.Currency, product.PriceInCents)).ToArray();
    }

    public async Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(string userId, CancellationToken ct)
    {
        var customer = await FindCustomerAsync(CustomerReference(userId), ct);
        if (customer is null) return Array.Empty<ShopperSubscription>();

        var rows = await ReadPagesAsync(page => _maxio.ListSubscriptionsAsync(customer.Id, page, ct));
        var subscriptions = new List<ShopperSubscription>();
        foreach (var row in rows)
        {
            var subscription = row?.Subscription ?? throw BillingException.InvalidResponse();
            if (subscription.Customer?.Id != customer.Id) throw BillingException.InvalidResponse();
            // Maxio also supports planless subscriptions, which this flow does not manage.
            if (subscription.Product is not null) subscriptions.Add(subscription.ToShopperSubscription(customer.Id));
        }
        return subscriptions;
    }

    public async Task<(ShopperSubscription Subscription, bool Created)> SubscribeAsync(ApplicationUser user,
        string planHandle, CancellationToken ct)
    {
        var customerReference = CustomerReference(user.Id);
        var subscriptionReference = Reference("eshop-sub", $"{customerReference}:{planHandle}");
        var customer = await FindCustomerAsync(customerReference, ct);

        if (customer is not null && await FindSubscriptionAsync(subscriptionReference, ct) is { } existing)
        {
            return (existing.ToShopperSubscription(customer.Id), false);
        }

        var products = await GetAvailableProductsAsync(ct);
        if (!products.Any(product => string.Equals(product.Handle, planHandle, StringComparison.Ordinal)))
        {
            throw new BillingException(StatusCodes.Status404NotFound, "The requested subscription plan is not available.");
        }

        if (customer is null)
        {
            if (string.IsNullOrWhiteSpace(user.Email))
            {
                throw new BillingException(StatusCodes.Status422UnprocessableEntity, "An account email is required to subscribe.");
            }
            (customer, _) = await CreateOrReconcileAsync(
                async () => ReadCustomer(await _maxio.CreateCustomerAsync(user.Email, customerReference, ct), customerReference),
                () => FindCustomerAsync(customerReference, ct), ct);
        }

        var (subscription, created) = await CreateOrReconcileAsync(
            async () => ReadSubscription(await _maxio.CreateSubscriptionAsync(customer.Id, planHandle, subscriptionReference, ct),
                subscriptionReference),
            () => FindSubscriptionAsync(subscriptionReference, ct), ct);
        return (subscription.ToShopperSubscription(customer.Id), created);
    }

    private async Task<List<Product>> GetAvailableProductsAsync(CancellationToken ct)
    {
        var rows = await ReadPagesAsync(page => _maxio.ListProductsAsync(page, ct));
        return rows.Select(row => row?.Product ?? throw BillingException.InvalidResponse())
            .Where(product => product.ArchivedAt is null && product.RequireCreditCard != true).ToList();
    }

    private async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct) =>
        await _maxio.FindCustomerAsync(reference, ct) is { } row ? ReadCustomer(row, reference) : null;

    private async Task<Subscription?> FindSubscriptionAsync(string reference, CancellationToken ct) =>
        await _maxio.FindSubscriptionAsync(reference, ct) is { } row ? ReadSubscription(row, reference) : null;

    private static Customer ReadCustomer(CustomerEnvelope? row, string reference) =>
        row?.Customer is { Id: > 0 } customer && customer.Reference == reference
            ? customer : throw BillingException.InvalidResponse();

    private static Subscription ReadSubscription(SubscriptionEnvelope? row, string reference) =>
        row?.Subscription is { Id: > 0 } subscription && subscription.Reference == reference
            ? subscription : throw BillingException.InvalidResponse();

    private static string CustomerReference(string userId) => Reference("eshop-customer", userId);

    // Keep the same references across instances/restarts, independent of email changes and Maxio numeric IDs.
    private static string Reference(string prefix, string key) =>
        $"{prefix}-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant()}";

    private static async Task<List<T>> ReadPagesAsync<T>(Func<int, Task<T[]?>> read)
    {
        var result = new List<T>();
        for (var page = 1; page <= 1000; page++)
        {
            var rows = await read(page) ?? throw BillingException.InvalidResponse();
            if (rows.Length == 0) return result;
            result.AddRange(rows);
        }
        throw BillingException.InvalidResponse();
    }

    private static async Task<(T Result, bool Created)> CreateOrReconcileAsync<T>(Func<Task<T>> create,
        Func<Task<T?>> find, CancellationToken ct) where T : class
    {
        try
        {
            return (await create(), true);
        }
        catch (MaxioHttpException error) when (error.StatusCode is HttpStatusCode.Conflict or
            HttpStatusCode.UnprocessableEntity || (int)error.StatusCode >= 500)
        {
            if (await FindAfterCreateAsync(find, ct) is { } found) return (found, false);
            throw error.StatusCode switch
            {
                HttpStatusCode.Conflict => new BillingException(StatusCodes.Status409Conflict,
                    "Maxio has already received this enrollment request. Check your subscriptions before retrying."),
                HttpStatusCode.UnprocessableEntity => new BillingException(StatusCodes.Status422UnprocessableEntity,
                    "Maxio rejected the enrollment. No subscription could be confirmed."),
                _ => error.AsBillingException()
            };
        }
        catch (BillingException error) when (error.StatusCode is StatusCodes.Status502BadGateway or StatusCodes.Status504GatewayTimeout)
        {
            if (await FindAfterCreateAsync(find, ct) is { } found) return (found, false);
            throw;
        }
    }

    private static async Task<T?> FindAfterCreateAsync<T>(Func<Task<T?>> find, CancellationToken ct) where T : class
    {
        // A duplicate token means Maxio received the first request, not that creation has completed.
        foreach (var delay in new[] { 0, 100, 300, 800 })
        {
            if (delay > 0) await Task.Delay(delay, ct);
            if (await find() is { } found) return found;
        }
        return null;
    }
}
