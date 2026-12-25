using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionBilling
{
    private const int PageSize = 200;
    private const string SubscriptionPrefix = "eshop-sub-v1-";
    private readonly MaxioClient _maxio;
    private readonly string? _familyHandle;
    private readonly bool _sandboxOnly;

    internal SubscriptionBilling(MaxioClient maxio, string? familyHandle, bool sandboxOnly)
    {
        _maxio = maxio;
        _familyHandle = familyHandle;
        _sandboxOnly = sandboxOnly;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> ListPlansAsync(CancellationToken ct)
    {
        var site = await ReadSiteAsync(ct);
        var plans = new List<SubscriptionPlanDto>();
        for (var page = 1; ; page++)
        {
            var products = await _maxio.ListProductsAsync(page, PageSize, ct);
            foreach (var item in products)
            {
                var product = item?.Product ?? throw new MaxioException(null);
                if (IsAvailable(product))
                    plans.Add(ToPlan(product, site.Currency));
            }
            if (products.Length < PageSize)
                return plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Handle, StringComparer.Ordinal).ToArray();
        }
    }

    public async Task<(SubscriptionDto Subscription, bool Created)> SubscribeAsync(
        string userId, string? email, string planHandle, CancellationToken ct)
    {
        var site = await ReadSiteAsync(ct);
        var customerReference = CustomerReference(userId);
        var subscriptionReference = SubscriptionPrefix + Digest(customerReference + ":" + planHandle);
        var customer = (await _maxio.FindCustomerAsync(customerReference, ct))?.Customer;
        if (customer != null)
            ValidateCustomer(customer, customerReference);

        var existing = (await _maxio.FindSubscriptionAsync(subscriptionReference, ct))?.Subscription;
        if (existing != null)
        {
            // A concurrent request may have created the customer after our first lookup.
            customer ??= (await _maxio.FindCustomerAsync(customerReference, ct))?.Customer;
            ValidateCustomer(customer, customerReference);
            return (ToOwnedSubscription(existing, customer!, subscriptionReference), false);
        }

        var product = (await _maxio.FindProductAsync(planHandle, ct))?.Product;
        if (product == null || !IsAvailable(product) || !string.Equals(product.Handle, planHandle, StringComparison.Ordinal))
            throw new BillingException(HttpStatusCode.NotFound, "No subscribable plan has that handle.");
        _ = ToPlan(product, site.Currency); // Don't enroll in a plan whose price/interval could not be confirmed.

        if (customer == null)
        {
            if (string.IsNullOrWhiteSpace(email))
                throw new BillingException(HttpStatusCode.UnprocessableEntity, "Your account needs an email address to subscribe.");

            customer = (await CreateOrFindAsync(
                () => _maxio.CreateCustomerAsync(email, customerReference, ct),
                () => _maxio.FindCustomerAsync(customerReference, ct), ct)).Resource.Customer;
            ValidateCustomer(customer, customerReference);
        }

        var collectionMethod = site.RelationshipInvoicingEnabled switch
        {
            true => "remittance",
            false => "invoice",
            null => throw new MaxioException(null)
        };
        var (result, created) = await CreateOrFindAsync(
            () => _maxio.CreateSubscriptionAsync(customer!.Id, planHandle, subscriptionReference, collectionMethod, ct),
            () => _maxio.FindSubscriptionAsync(subscriptionReference, ct), ct);
        return (ToOwnedSubscription(result.Subscription, customer!, subscriptionReference), created);
    }

    public async Task<IReadOnlyList<SubscriptionDto>> ListMineAsync(string userId, CancellationToken ct)
    {
        if (_sandboxOnly)
            await ReadSiteAsync(ct);

        var reference = CustomerReference(userId);
        var match = await _maxio.FindCustomerAsync(reference, ct);
        if (match == null)
            return Array.Empty<SubscriptionDto>();
        ValidateCustomer(match.Customer, reference);
        var subscriptions = await _maxio.ListSubscriptionsAsync(match.Customer!.Id, ct);
        return subscriptions.Select(s => s?.Subscription ?? throw new MaxioException(null))
            .Where(s => s.Reference?.StartsWith(SubscriptionPrefix, StringComparison.Ordinal) == true)
            .Select(s => ToOwnedSubscription(s, match.Customer, s.Reference!))
            .OrderByDescending(s => s.Id).ToArray();
    }

    private async Task<MaxioSite> ReadSiteAsync(CancellationToken ct)
    {
        var site = (await _maxio.ReadSiteAsync(ct)).Site ?? throw new MaxioException(null);
        if (_sandboxOnly && site.Test != true)
            throw new BillingException(HttpStatusCode.ServiceUnavailable, "Development billing requires a Maxio test site.");
        return site;
    }

    // Maxio enforces both references at the site level. A failed/ambiguous write is reconciled by
    // a read, never by repeating the write in the same request. References remain stable across app instances.
    private static async Task<(T Resource, bool Created)> CreateOrFindAsync<T>(
        Func<Task<T>> create, Func<Task<T?>> find, CancellationToken ct) where T : class
    {
        try { return (await create(), true); }
        catch (MaxioException ex) when (ex.MayHaveCreated)
        {
            var existing = await find();
            if (existing == null)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
                existing = await find();
            }
            if (existing != null)
                return (existing, false);
            throw;
        }
    }

    private bool IsAvailable(MaxioProduct product) => product.ArchivedAt == null && product.RequireCreditCard == false
        && string.Equals(product.ProductFamily?.Handle, _familyHandle, StringComparison.Ordinal);

    private static SubscriptionPlanDto ToPlan(MaxioProduct product, string? currency)
    {
        if (string.IsNullOrWhiteSpace(product.Handle) || string.IsNullOrWhiteSpace(product.Name) ||
            product.PriceInCents is not >= 0 || product.Interval is not > 0 ||
            string.IsNullOrWhiteSpace(product.IntervalUnit) || string.IsNullOrWhiteSpace(currency))
            throw new MaxioException(null);
        return new(product.Handle, product.Name, product.Description, product.PriceInCents.Value, currency,
            product.Interval.Value, product.IntervalUnit);
    }

    private static SubscriptionDto ToOwnedSubscription(MaxioSubscription? subscription, MaxioCustomer customer, string reference)
    {
        if (subscription == null || subscription.Id <= 0 || subscription.Reference != reference ||
            subscription.Customer?.Id != customer.Id || subscription.Customer.Reference != customer.Reference ||
            string.IsNullOrWhiteSpace(subscription.State) || subscription.Product == null ||
            string.IsNullOrWhiteSpace(subscription.Product.Handle) || string.IsNullOrWhiteSpace(subscription.Product.Name) ||
            string.IsNullOrWhiteSpace(subscription.Currency) || subscription.ProductPriceInCents is not >= 0)
            throw new MaxioException(null);
        return new(subscription.Id, subscription.Product.Handle, subscription.Product.Name,
            subscription.ProductPriceInCents.Value, subscription.Currency, subscription.State, subscription.NextAssessmentAt);
    }

    private static void ValidateCustomer(MaxioCustomer? customer, string reference)
    {
        if (customer == null || customer.Id <= 0 || customer.Reference != reference)
            throw new MaxioException(null);
    }

    private static string CustomerReference(string userId) => "eshop-customer-v1-" + Digest(userId);
    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}

internal sealed class BillingException(HttpStatusCode status, string message) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
}

public sealed record SubscriptionPlanDto(string Handle, string Name, string? Description, long PriceInCents,
    string Currency, int Interval, string IntervalUnit);

public sealed record SubscriptionDto(long Id, string PlanHandle, string PlanName, long PriceInCents,
    string Currency, string State, DateTimeOffset? NextBillingDate);
