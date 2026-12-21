using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Orchestrates the subscribe flow against Maxio as the system of record.
/// Idempotency comes from deterministic Maxio references plus lookup-before-create;
/// a per-process gate collapses concurrent double-clicks within one instance. Across
/// instances, Maxio's unique customer reference and the re-lookup on conflict are the
/// final guard.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(5);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.Ordinal);

    private readonly IMaxioClient _client;
    private readonly IMemoryCache _cache;
    private readonly IOptions<MaxioOptions> _options;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        IMaxioClient client,
        IMemoryCache cache,
        IOptions<MaxioOptions> options,
        ILogger<SubscriptionService> logger)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var family = _options.Value.ProductFamilyHandle;
        if (string.IsNullOrWhiteSpace(family))
        {
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is not configured.");
        }

        var cacheKey = $"maxio:plans:{family}";
        if (_cache.TryGetValue(cacheKey, out IReadOnlyList<SubscriptionPlanDto>? cached) && cached is not null)
        {
            return cached;
        }

        var products = await _client.ListProductsAsync(cancellationToken);
        var plans = new List<SubscriptionPlanDto>();

        foreach (var product in products.Where(p =>
                     p.ArchivedAt is null &&
                     !p.RequireCreditCard &&
                     !string.IsNullOrWhiteSpace(p.Handle) &&
                     string.Equals(p.ProductFamily?.Handle, family, StringComparison.OrdinalIgnoreCase)))
        {
            var pricePoints = await GetPricePointsAsync(product.Handle!, cancellationToken);
            var pricePoint = PreferredPricePoint(pricePoints);

            plans.Add(new SubscriptionPlanDto
            {
                Handle = product.Handle!,
                Name = product.Name ?? product.Handle!,
                Description = product.Description,
                PriceInCents = pricePoint?.PriceInCents ?? product.PriceInCents,
                Interval = pricePoint?.Interval ?? product.Interval,
                IntervalUnit = pricePoint?.IntervalUnit ?? product.IntervalUnit,
                PricePointName = pricePoint?.Name ?? product.ProductPricePointName,
                PricePointHandle = pricePoint?.Handle,
                ProductFamilyHandle = family
            });
        }

        if (plans.Count == 0)
        {
            throw new SubscriptionPlanNotFoundException(
                $"No subscribable Maxio products were found for product family '{family}'.");
        }

        var result = plans
            .OrderBy(plan => plan.PriceInCents)
            .ThenBy(plan => plan.Handle, StringComparer.Ordinal)
            .ToList();

        _cache.Set(cacheKey, result, CacheDuration);
        return result;
    }

    public async Task<SubscriptionDto> SubscribeAsync(
        SubscriptionIdentity identity,
        string? planHandle,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(identity.UserKey))
        {
            throw new UnauthorizedAccessException("A JWT identity is required to subscribe.");
        }

        var plans = await GetPlansAsync(cancellationToken);
        // With no explicit handle, use the catalog's flagship (highest-priced) plan. In the
        // seeded sandbox that is the Pro Plan; no handle is hard-coded in the build.
        var plan = string.IsNullOrWhiteSpace(planHandle)
            ? plans.OrderByDescending(candidate => candidate.PriceInCents).ThenBy(candidate => candidate.Handle).First()
            : plans.FirstOrDefault(candidate => string.Equals(candidate.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase));

        if (plan is null)
        {
            throw new SubscriptionPlanNotFoundException(
                $"Plan '{planHandle}' is not available in the configured Maxio product family.");
        }

        var customerReference = MaxioReferenceBuilder.Customer(identity.UserKey);
        var subscriptionReference = MaxioReferenceBuilder.Subscription(identity.UserKey, plan.Handle);
        var gate = Gates.GetOrAdd(customerReference, _ => new SemaphoreSlim(1, 1));

        await gate.WaitAsync(cancellationToken);
        try
        {
            var customer = await _client.FindCustomerByReferenceAsync(customerReference, cancellationToken);
            if (customer is null)
            {
                try
                {
                    customer = await _client.CreateCustomerAsync(new MaxioCreateCustomerAttributes
                    {
                        FirstName = DeriveFirstName(identity),
                        LastName = "eShopOnWeb",
                        Email = identity.Email,
                        Reference = customerReference
                    }, cancellationToken);
                }
                catch (MaxioApiException ex) when (IsConflict(ex.StatusCode))
                {
                    // Another instance created the customer first; reuse it.
                    var racedCustomer = await _client.FindCustomerByReferenceAsync(customerReference, cancellationToken);
                    if (racedCustomer is null)
                    {
                        throw;
                    }

                    customer = racedCustomer;
                }
            }

            var existing = await _client.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
            if (existing is not null)
            {
                _logger.LogInformation(
                    "Subscription {SubscriptionReference} already exists for this user and plan; returning it unchanged.",
                    subscriptionReference);
                var existingPricePoints = await GetPricePointsAsync(plan.Handle, cancellationToken);
                return Map(existing, created: false, existingPricePoints);
            }

            var collectionMethod = await GetPaymentCollectionMethodAsync(cancellationToken);
            MaxioSubscription createdSubscription;
            var wasCreated = true;
            try
            {
                createdSubscription = await _client.CreateSubscriptionAsync(new MaxioCreateSubscriptionAttributes
                {
                    ProductHandle = plan.Handle,
                    CustomerId = customer.Id,
                    Reference = subscriptionReference,
                    PaymentCollectionMethod = collectionMethod
                }, cancellationToken);
            }
            catch (MaxioApiException ex) when (IsConflict(ex.StatusCode))
            {
                var racedSubscription = await _client.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
                if (racedSubscription is null)
                {
                    throw;
                }

                createdSubscription = racedSubscription;
                wasCreated = false;
            }

            var createdPricePoints = await GetPricePointsAsync(plan.Handle, cancellationToken);
            return Map(createdSubscription, wasCreated, createdPricePoints);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetSubscriptionsAsync(
        SubscriptionIdentity identity,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(identity.UserKey))
        {
            throw new UnauthorizedAccessException("A JWT identity is required to read subscriptions.");
        }

        var customer = await _client.FindCustomerByReferenceAsync(
            MaxioReferenceBuilder.Customer(identity.UserKey), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _client.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var result = new List<SubscriptionDto>();

        foreach (var subscription in subscriptions)
        {
            var handle = subscription.Product?.Handle ?? HandleFromReference(subscription.Reference);
            var pricePoints = string.IsNullOrWhiteSpace(handle)
                ? Array.Empty<MaxioPricePoint>()
                : await GetPricePointsAsync(handle, cancellationToken);

            result.Add(Map(subscription, created: false, pricePoints));
        }

        return result;
    }

    private async Task<string> GetPaymentCollectionMethodAsync(CancellationToken cancellationToken)
    {
        const string cacheKey = "maxio:site:collection-method";
        if (_cache.TryGetValue(cacheKey, out string? cached) && !string.IsNullOrWhiteSpace(cached))
        {
            return cached;
        }

        var site = await _client.ReadSiteAsync(cancellationToken);

        // Collection-Method enum values from the spec: remittance/prepaid for Relationship
        // Invoicing sites, invoice/automatic for legacy Statements sites. Invoice-based
        // collection is what lets these no-card plans subscribe successfully.
        var method = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
        _cache.Set(cacheKey, method, CacheDuration);
        return method;
    }

    private async Task<IReadOnlyList<MaxioPricePoint>> GetPricePointsAsync(
        string productHandle,
        CancellationToken cancellationToken)
    {
        var cacheKey = $"maxio:price-points:{productHandle}";
        if (_cache.TryGetValue(cacheKey, out IReadOnlyList<MaxioPricePoint>? cached) && cached is not null)
        {
            return cached;
        }

        IReadOnlyList<MaxioPricePoint> pricePoints;
        try
        {
            pricePoints = await _client.ListProductPricePointsAsync(productHandle, cancellationToken);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            pricePoints = Array.Empty<MaxioPricePoint>();
        }

        _cache.Set(cacheKey, pricePoints, CacheDuration);
        return pricePoints;
    }

    private static MaxioPricePoint? PreferredPricePoint(IEnumerable<MaxioPricePoint> pricePoints) =>
        pricePoints
            .Where(point => point.ArchivedAt is null)
            .OrderBy(point => point.Type switch
            {
                "default" => 0,
                "catalog" => 1,
                _ => 2
            })
            .ThenBy(point => point.Id)
            .FirstOrDefault();

    private static bool IsConflict(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict;

    private static string DeriveFirstName(SubscriptionIdentity identity)
    {
        var source = string.IsNullOrWhiteSpace(identity.DisplayName) ? identity.Email : identity.DisplayName;
        if (string.IsNullOrWhiteSpace(source))
        {
            return "eShop";
        }

        var localPart = source.Split('@')[0].Trim();
        return localPart.Length == 0 ? "eShop" : localPart.Substring(0, Math.Min(localPart.Length, 50));
    }

    private static string? HandleFromReference(string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            return null;
        }

        var segments = reference.Split(':');
        return segments.Length >= 3 ? segments[^1] : null;
    }

    private static SubscriptionDto Map(
        MaxioSubscription subscription,
        bool created,
        IReadOnlyList<MaxioPricePoint> pricePoints)
    {
        var pricePoint = pricePoints.FirstOrDefault(point => point.Id == subscription.ProductPricePointId)
                         ?? PreferredPricePoint(pricePoints);

        return new SubscriptionDto
        {
            Id = subscription.Id,
            State = subscription.State,
            Reference = subscription.Reference,
            PlanHandle = subscription.Product?.Handle ?? HandleFromReference(subscription.Reference) ?? string.Empty,
            PlanName = subscription.Product?.Name,
            PriceInCents = subscription.ProductPriceInCents != 0
                ? subscription.ProductPriceInCents
                : pricePoint?.PriceInCents ?? 0,
            PricePointName = pricePoint?.Name,
            PricePointHandle = pricePoint?.Handle,
            Interval = pricePoint?.Interval ?? subscription.Product?.Interval ?? 0,
            IntervalUnit = pricePoint?.IntervalUnit ?? subscription.Product?.IntervalUnit,
            // current_period_ends_at is the next scheduled charge; next_assessment_at is the retry date.
            NextBillingDate = subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
            ActivatedAt = subscription.ActivatedAt,
            CreatedAt = subscription.CreatedAt,
            CustomerId = subscription.Customer?.Id ?? 0,
            CustomerReference = subscription.Customer?.Reference,
            Created = created
        };
    }
}
