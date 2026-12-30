using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public interface IPlanCatalog
{
    /// <summary>The plans offered for subscription (the configured product family's live products).</summary>
    Task<PlanCatalog> GetAsync(CancellationToken callerAborted);

    /// <summary>
    /// The offered plan with this handle, or null when the shop does not offer it. This is the only gate a
    /// caller-supplied plan handle passes before subscribe or switch.
    /// </summary>
    Task<SubscriptionPlan?> FindOfferedAsync(string handle, CancellationToken callerAborted);
}

/// <summary>
/// Reads the offered plans from Maxio: every non-archived product of the product family named by
/// <c>Maxio:ProductFamilyHandle</c>, addressed by handle (numeric ids are not stable across re-seeds).
/// </summary>
public sealed class MaxioPlanCatalog : IPlanCatalog
{
    internal const int PerPage = 200;   // the operation's documented maximum
    internal const int MaxPages = 10;   // backstop: 2,000 plans; hitting it marks the catalog partial

    private const string CacheKey = "maxio:plan-catalog";

    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioPlanCatalog> _logger;

    public MaxioPlanCatalog(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, IMemoryCache cache,
        ILogger<MaxioPlanCatalog> logger)
    {
        _client = client;
        _settings = settings.Value;
        _cache = cache;
        _logger = logger;
    }

    public async Task<PlanCatalog> GetAsync(CancellationToken callerAborted) =>
        (await GetAsync(useCache: true, callerAborted)).Catalog;

    public async Task<SubscriptionPlan?> FindOfferedAsync(string handle, CancellationToken callerAborted)
    {
        var wanted = handle.Trim();
        var (catalog, fromCache) = await GetAsync(useCache: true, callerAborted);
        var plan = Find(catalog, wanted);
        if (plan is null && fromCache)
        {
            // The cached copy may predate a newly added plan: confirm against Maxio before refusing.
            (catalog, _) = await GetAsync(useCache: false, callerAborted);
            plan = Find(catalog, wanted);
        }

        if (plan is null && !catalog.IsComplete)
            throw new BillingException(BillingErrorKind.ProviderUnavailable,
                "The plan catalog could not be read completely, so the plan could not be verified. Please retry.");
        return plan;
    }

    private static SubscriptionPlan? Find(PlanCatalog catalog, string handle) =>
        catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, handle, StringComparison.Ordinal));

    private async Task<(PlanCatalog Catalog, bool FromCache)> GetAsync(bool useCache, CancellationToken callerAborted)
    {
        if (useCache && _cache.TryGetValue(CacheKey, out PlanCatalog? cached) && cached is not null)
            return (cached, true);

        var familyId = "handle:" + _settings.ProductFamilyHandle!.Trim();
        var plans = new List<SubscriptionPlan>();
        var complete = false;

        using var scope = new CallScope(TimeSpan.FromSeconds(_settings.RequestBudgetSeconds), callerAborted);
        try
        {
            for (var page = 1; page <= MaxPages; page++)
            {
                var products = await _client.ProductFamilies.ListProductsForProductFamily(
                    new ListProductsForProductFamilyRequest
                    {
                        ProductFamilyId = familyId,
                        Page = page,
                        PerPage = PerPage,
                    },
                    cancellationToken: scope.Read);

                plans.AddRange(products.Select(r => ToPlan(r.Product)).OfType<SubscriptionPlan>());

                if (products.Count < PerPage)
                {
                    complete = true;   // a short (or empty) page is the end of the list
                    break;
                }
            }
        }
        catch (Exception ex) when (!callerAborted.IsCancellationRequested)
        {
            var failure = MaxioFailures.Translate(ex, "ListProductsForProductFamily", _logger);
            if (failure.Kind == BillingErrorKind.NotFound)
            {
                // A missing family is a deployment fault (Maxio:ProductFamilyHandle), not the caller's.
                _logger.LogCritical("Maxio product family '{Family}' was not found; check Maxio:ProductFamilyHandle", _settings.ProductFamilyHandle);
                throw new BillingException(BillingErrorKind.ProviderUnavailable, "The plan catalog is currently unavailable.",
                    innerException: ex);
            }
            throw failure;
        }

        if (!complete)
            _logger.LogWarning("Plan catalog for family {Family} hit the {MaxPages}-page cap; returning a partial catalog",
                _settings.ProductFamilyHandle, MaxPages);

        var catalog = new PlanCatalog(plans, complete);
        if (complete && _settings.PlanCacheSeconds > 0)
            _cache.Set(CacheKey, catalog, TimeSpan.FromSeconds(_settings.PlanCacheSeconds));
        return (catalog, false);
    }

    private static SubscriptionPlan? ToPlan(Product? product)
    {
        if (product is null || string.IsNullOrWhiteSpace(product.Handle) || product.ArchivedAt is not null)
            return null;

        return new SubscriptionPlan(
            Handle: product.Handle,
            Name: string.IsNullOrWhiteSpace(product.Name) ? product.Handle : product.Name,
            Description: product.Description,
            PriceInCents: product.PriceInCents ?? 0,
            Interval: product.Interval,
            IntervalUnit: product.IntervalUnit?.ToString(),
            RequiresPaymentMethod: product.RequireCreditCard ?? false);
    }
}
