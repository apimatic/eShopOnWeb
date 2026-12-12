using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The plans offered for subscription: the non-archived products of the configured Maxio product family.
/// The same reader serves <c>GET /api/subscription-plans</c> and the subscribe invariant check.
/// </summary>
public sealed class SubscriptionPlanCatalog
{
    /// <summary>Backstop against a provider that never signals the end of the list.</summary>
    public const int MaxPages = 5;

    private readonly MaxioBillingGateway _gateway;
    private readonly IMemoryCache _cache;
    private readonly MaxioSettings _settings;
    private readonly ILogger<SubscriptionPlanCatalog> _logger;

    public SubscriptionPlanCatalog(MaxioBillingGateway gateway, IMemoryCache cache, IOptions<MaxioSettings> settings, ILogger<SubscriptionPlanCatalog> logger)
    {
        _gateway = gateway;
        _cache = cache;
        _settings = settings.Value;
        _logger = logger;
    }

    private string CacheKey => "maxio:plans:" + _settings.ProductFamilyHandle;

    public async Task<PlanCatalog> GetPlansAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(CacheKey, out PlanCatalog? cached) && cached is not null)
        {
            return cached;
        }

        var plans = new List<SubscriptionPlan>();
        var truncated = true;
        for (var page = 1; page <= MaxPages; page++)
        {
            var result = await _gateway.ListPlansPageAsync(page, cancellationToken);
            plans.AddRange(result.Plans);

            // A short (or empty) page is the last page. Compare against what Maxio returned, not what we kept
            // after dropping archived products.
            if (result.ReturnedCount < MaxioBillingGateway.ProductPageSize)
            {
                truncated = false;
                break;
            }
        }

        if (truncated)
        {
            _logger.LogWarning("Plan catalog reached the {MaxPages}-page cap; the plan list is incomplete.", MaxPages);
        }

        var catalog = new PlanCatalog(
            plans.GroupBy(p => p.Handle, StringComparer.Ordinal).Select(g => g.First()).OrderBy(p => p.PriceInCents).ToList(),
            truncated);

        // Only a complete list is cached; a truncated one is retried on the next request.
        if (!truncated && _settings.PlanCacheDuration > TimeSpan.Zero)
        {
            _cache.Set(CacheKey, catalog, _settings.PlanCacheDuration);
        }

        return catalog;
    }

    /// <summary>
    /// Resolves a caller-supplied plan handle against the offered plans (the cross-operation invariant:
    /// a handle passed to CreateSubscription must be one this family's listing returned).
    /// </summary>
    public async Task<SubscriptionPlan> ResolvePlanAsync(string planHandle, CancellationToken cancellationToken)
    {
        var catalog = await GetPlansAsync(cancellationToken);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is not null)
        {
            return plan;
        }

        if (catalog.Truncated)
        {
            // We cannot prove the handle is not offered — refuse rather than reject a possibly valid plan.
            throw new BillingException(BillingErrorKind.Unavailable, "The plan catalog could not be fully loaded. Please retry shortly.");
        }

        throw new BillingException(BillingErrorKind.InvalidRequest, $"'{planHandle}' is not an available subscription plan.");
    }
}
