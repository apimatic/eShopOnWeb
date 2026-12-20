using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Resolves the configured Maxio product family into the plans a shopper can subscribe to and
/// maps Maxio subscriptions back to the API's view model.
/// </summary>
internal interface ISubscriptionCatalog
{
    Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken);

    Task<SubscriptionPlanDto?> FindPlanAsync(string productHandle, CancellationToken cancellationToken);

    SubscriptionDto MapSubscription(MaxioSubscription subscription, IReadOnlyList<SubscriptionPlanDto> plans);

    Task<IReadOnlyList<SubscriptionDto>> MapSubscriptionsAsync(IEnumerable<MaxioSubscription> subscriptions,
        CancellationToken cancellationToken);
}

internal sealed class SubscriptionCatalog : ISubscriptionCatalog
{
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(2);

    private readonly IMaxioClient _client;
    private readonly IMemoryCache _cache;
    private readonly MaxioOptions _options;

    public SubscriptionCatalog(IMaxioClient client, IMemoryCache cache, IOptions<MaxioOptions> options)
    {
        _client = client;
        _cache = cache;
        _options = options.Value;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken)
    {
        // The catalog is looked up by the configured stable handle, never by a numeric id.
        var cacheKey = $"maxio:plans:{_options.ProductFamilyHandle}";
        return await _cache.GetOrCreateAsync(cacheKey, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = CacheDuration;
            var products = await _client.ListFamilyProductsAsync(_options.ProductFamilyHandle, cancellationToken);

            var plans = new List<SubscriptionPlanDto>();
            foreach (var product in products.Where(p => string.IsNullOrEmpty(p.ArchivedAt)).OrderBy(p => p.Name))
            {
                if (string.IsNullOrWhiteSpace(product.Handle))
                {
                    // Without a handle we cannot address the plan by a stable identifier.
                    continue;
                }

                var pricePoints = await _client.ListPricePointsAsync(product.Id, cancellationToken);
                foreach (var pricePoint in pricePoints
                             .Where(p => string.IsNullOrEmpty(p.ArchivedAt))
                             .OrderBy(p => p.Name))
                {
                    plans.Add(new SubscriptionPlanDto
                    {
                        ProductId = product.Id,
                        ProductHandle = product.Handle,
                        PlanName = product.Name ?? product.Handle,
                        PricePointId = pricePoint.Id,
                        PricePointHandle = pricePoint.Handle,
                        PricePointName = pricePoint.Name ?? product.ProductPricePointName ?? string.Empty,
                        IsDefault = product.DefaultPricePointId == pricePoint.Id ||
                                    string.Equals(pricePoint.Type, "default", StringComparison.OrdinalIgnoreCase),
                        PriceInCents = pricePoint.PriceInCents,
                        Interval = pricePoint.Interval ?? product.Interval,
                        IntervalUnit = pricePoint.IntervalUnit ?? product.IntervalUnit,
                        RequiresPaymentMethod = product.RequireCreditCard
                    });
                }
            }

            return (IReadOnlyList<SubscriptionPlanDto>)plans;
        }) ?? Array.Empty<SubscriptionPlanDto>();
    }

    public async Task<SubscriptionPlanDto?> FindPlanAsync(string productHandle, CancellationToken cancellationToken)
    {
        var plans = await GetPlansAsync(cancellationToken);
        return plans.FirstOrDefault(p =>
            string.Equals(p.ProductHandle, productHandle, StringComparison.OrdinalIgnoreCase));
    }

    public SubscriptionDto MapSubscription(MaxioSubscription subscription, IReadOnlyList<SubscriptionPlanDto> plans)
    {
        var product = subscription.Product;
        var plan = plans.FirstOrDefault(p =>
            string.Equals(p.ProductHandle, product?.Handle, StringComparison.OrdinalIgnoreCase) &&
            p.PricePointId == subscription.ProductPricePointId);

        return new SubscriptionDto
        {
            Id = subscription.Id,
            Reference = subscription.Reference ?? string.Empty,
            ProductHandle = product?.Handle,
            PlanName = product?.Name ?? plan?.PlanName ?? string.Empty,
            PricePointId = subscription.ProductPricePointId ?? plan?.PricePointId,
            PricePointName = plan?.PricePointName ?? product?.ProductPricePointName
                             ?? subscription.ProductPricePointType ?? string.Empty,
            PriceInCents = subscription.ProductPriceInCents != 0
                ? subscription.ProductPriceInCents
                : plan?.PriceInCents ?? 0,
            State = subscription.State,
            PaymentCollectionMethod = subscription.PaymentCollectionMethod,
            // The spec states that next_billing_at is request-only and that clients should
            // read current_period_ends_at from responses.
            NextBillingDate = subscription.CurrentPeriodEndsAt,
            ActivatedAt = subscription.ActivatedAt
        };
    }

    public async Task<IReadOnlyList<SubscriptionDto>> MapSubscriptionsAsync(
        IEnumerable<MaxioSubscription> subscriptions, CancellationToken cancellationToken)
    {
        var plans = await GetPlansAsync(cancellationToken);
        return subscriptions.Select(subscription => MapSubscription(subscription, plans)).ToList();
    }
}
