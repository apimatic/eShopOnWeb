using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public interface IMaxioSubscriptionService
{
    Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken);
    Task<(MySubscriptionDto Subscription, bool Created)> SubscribeAsync(ApplicationUser user, string planHandle, CancellationToken cancellationToken);
    Task<IReadOnlyList<MySubscriptionDto>> GetMySubscriptionsAsync(ApplicationUser user, CancellationToken cancellationToken);
}

internal sealed class MaxioSubscriptionService : IMaxioSubscriptionService
{
    private static readonly SemaphoreSlim[] UserLocks = CreateUserLocks();
    private static readonly HashSet<string> TerminalStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "trial_ended"
    };

    private readonly IMaxioApiClient _maxio;
    private readonly MaxioBillingOptions _options;
    private readonly IMemoryCache _cache;

    public MaxioSubscriptionService(IMaxioApiClient maxio, IOptions<MaxioBillingOptions> options, IMemoryCache cache)
    {
        _maxio = maxio;
        _options = options.Value;
        _cache = cache;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var familyHandle = GetProductFamilyHandle();
        var products = await _maxio.ListProductsForFamilyAsync(familyHandle, cancellationToken);
        var currency = await GetSiteCurrencyAsync(cancellationToken);

        return products
            .Where(product => !string.IsNullOrWhiteSpace(product.Handle))
            .OrderBy(product => product.Name, StringComparer.OrdinalIgnoreCase)
            .Select(product => new SubscriptionPlanDto(
                product.Handle!,
                product.Name ?? product.Handle!,
                product.Description,
                product.PriceInCents,
                currency,
                product.Interval,
                product.IntervalUnit ?? "month",
                product.RequireCreditCard))
            .ToArray();
    }

    public async Task<(MySubscriptionDto Subscription, bool Created)> SubscribeAsync(
        ApplicationUser user,
        string planHandle,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("A plan handle is required.", nameof(planHandle));
        }

        var userLock = GetUserLock(user.Id);
        await userLock.WaitAsync(cancellationToken);
        try
        {
            var plans = await _maxio.ListProductsForFamilyAsync(GetProductFamilyHandle(), cancellationToken);
            var plan = plans.FirstOrDefault(product =>
                string.Equals(product.Handle, planHandle, StringComparison.OrdinalIgnoreCase) && product.ArchivedAt is null);
            if (plan is null || string.IsNullOrWhiteSpace(plan.Handle))
            {
                throw new SubscriptionPlanNotFoundException();
            }

            var customer = await GetOrCreateCustomerAsync(user, cancellationToken);
            var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);

            var existing = subscriptions.FirstOrDefault(subscription =>
                IsCurrent(subscription.State) &&
                string.Equals(subscription.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                return (await ToDtoAsync(existing, cancellationToken), false);
            }

            var reference = GetNextSubscriptionReference(user.Id, plan.Handle, subscriptions);
            var site = await GetSiteAsync(cancellationToken);
            var collectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";

            try
            {
                var created = await _maxio.CreateSubscriptionAsync(customer.Id, plan.Handle, reference, collectionMethod, cancellationToken);
                return (await ToDtoAsync(created, cancellationToken), true);
            }
            catch (MaxioApiException)
            {
                // A network timeout or lost response can happen after Maxio commits the
                // subscription. Re-read the system of record before reporting failure.
                var afterFailure = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
                var committed = afterFailure.FirstOrDefault(subscription =>
                    (IsCurrent(subscription.State) && string.Equals(subscription.Reference, reference, StringComparison.Ordinal)) ||
                    (IsCurrent(subscription.State) && string.Equals(subscription.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase)));
                if (committed is not null)
                {
                    return (await ToDtoAsync(committed, cancellationToken), false);
                }

                throw;
            }
        }
        finally
        {
            userLock.Release();
        }
    }

    public async Task<IReadOnlyList<MySubscriptionDto>> GetMySubscriptionsAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var customer = await _maxio.FindCustomerByReferenceAsync(user.Id, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<MySubscriptionDto>();
        }

        var prefix = $"eshop:{user.Id}:";
        var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var ownedSubscriptions = subscriptions
            .Where(subscription => subscription.Reference?.StartsWith(prefix, StringComparison.Ordinal) == true)
            .ToArray();

        var currency = await GetSiteCurrencyAsync(cancellationToken);
        return ownedSubscriptions.Select(subscription => MaxioSubscriptionMapper.ToDto(subscription, currency)).ToArray();
    }

    private async Task<MaxioCustomer> GetOrCreateCustomerAsync(ApplicationUser user, CancellationToken cancellationToken)
    {
        var existing = await _maxio.FindCustomerByReferenceAsync(user.Id, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            return await _maxio.CreateCustomerAsync(user, user.Id, cancellationToken);
        }
        catch (MaxioApiException)
        {
            // Customer references are unique in Maxio. This also handles two PublicApi
            // instances racing to create the same eShopOnWeb customer.
            var createdByConcurrentRequest = await _maxio.FindCustomerByReferenceAsync(user.Id, cancellationToken);
            if (createdByConcurrentRequest is not null)
            {
                return createdByConcurrentRequest;
            }

            throw;
        }
    }

    private async Task<MySubscriptionDto> ToDtoAsync(MaxioSubscription subscription, CancellationToken cancellationToken)
    {
        var currency = subscription.Currency;
        if (string.IsNullOrWhiteSpace(currency))
        {
            currency = await GetSiteCurrencyAsync(cancellationToken);
        }

        return MaxioSubscriptionMapper.ToDto(subscription, currency);
    }

    private async Task<string> GetSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        var site = await GetSiteAsync(cancellationToken);
        return site.Currency ?? string.Empty;
    }

    private Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        var cacheKey = "maxio-site:" + (_options.Subdomain ?? _options.BaseUrl ?? "configured-site");
        return _cache.GetOrCreateAsync(cacheKey, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
            return await _maxio.GetSiteAsync(cancellationToken);
        })!;
    }

    private string GetProductFamilyHandle()
    {
        return !string.IsNullOrWhiteSpace(_options.ProductFamilyHandle)
            ? _options.ProductFamilyHandle
            : throw new InvalidOperationException("Maxio:ProductFamilyHandle is required to use subscription billing.");
    }

    private static bool IsCurrent(string? state) => !TerminalStates.Contains(state ?? string.Empty);

    private static string GetNextSubscriptionReference(string userId, string planHandle, IReadOnlyList<MaxioSubscription> subscriptions)
    {
        var reference = $"eshop:{userId}:{planHandle}";
        var existingReferences = new HashSet<string>(subscriptions.Select(subscription => subscription.Reference ?? string.Empty), StringComparer.Ordinal);
        if (!existingReferences.Contains(reference))
        {
            return reference;
        }

        for (var sequence = 2; ; sequence++)
        {
            var candidate = $"{reference}:{sequence}";
            if (!existingReferences.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    private static SemaphoreSlim GetUserLock(string userId)
    {
        var index = (StringComparer.Ordinal.GetHashCode(userId) & int.MaxValue) % UserLocks.Length;
        return UserLocks[index];
    }

    private static SemaphoreSlim[] CreateUserLocks()
    {
        var locks = new SemaphoreSlim[256];
        for (var index = 0; index < locks.Length; index++)
        {
            locks[index] = new SemaphoreSlim(1, 1);
        }

        return locks;
    }
}

internal sealed class SubscriptionPlanNotFoundException : Exception
{
}
