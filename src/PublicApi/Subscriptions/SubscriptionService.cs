using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Configuration;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Implements the subscribe flow on top of Maxio, with Maxio as the system of record.
/// Idempotency is provided by app-owned, deterministic references plus lookup-before-create;
/// Maxio enforces uniqueness of both customer and subscription references.
/// </summary>
public sealed class SubscriptionService : ISubscriptionService
{
    private static readonly TimeSpan PlansCacheDuration = TimeSpan.FromMinutes(5);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> OperationGates = new();

    private readonly IMaxioClient _maxio;
    private readonly IMemoryCache _cache;
    private readonly IOptions<MaxioSettings> _settings;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        IMaxioClient maxio,
        IMemoryCache cache,
        IOptions<MaxioSettings> settings,
        ILogger<SubscriptionService> logger)
    {
        _maxio = maxio;
        _cache = cache;
        _settings = settings;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlanDto>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var products = await GetConfiguredPlansAsync(cancellationToken);

        return products.Select(ToPlanDto).ToList();
    }

    public async Task<SubscriptionResult> SubscribeAsync(
        CustomerIdentity customer,
        string planHandle,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new SubscriptionPlanNotFoundException(planHandle ?? string.Empty);
        }

        var plans = await GetConfiguredPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(product =>
            string.Equals(product.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        var handle = plan.Handle!;
        var subscriptionReference = $"{customer.Reference}:{handle.ToLowerInvariant()}";
        var gate = OperationGates.GetOrAdd(subscriptionReference, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);

        try
        {
            var existing = await _maxio.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
            if (existing is not null)
            {
                _logger.LogInformation("Subscription {Reference} already exists in Maxio; returning it without creating another.", subscriptionReference);
                return new SubscriptionResult(ToSubscriptionDto(existing), Created: false);
            }

            var maxioCustomer = await EnsureCustomerAsync(customer, cancellationToken);

            MaxioSubscription subscription;
            try
            {
                subscription = await _maxio.CreateSubscriptionAsync(new MaxioCreateSubscriptionRequest
                {
                    Subscription = new MaxioCreateSubscriptionAttributes
                    {
                        CustomerId = maxioCustomer.Id,
                        ProductHandle = handle,
                        Reference = subscriptionReference
                    }
                }, cancellationToken);
            }
            catch (MaxioApiException ex) when (ex.StatusCode == (int)HttpStatusCode.UnprocessableEntity)
            {
                // A simultaneous request from another process may have won the race.
                // Maxio rejects the duplicate reference; read the winner back instead.
                var raced = await _maxio.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
                if (raced is null)
                {
                    throw;
                }

                _logger.LogInformation("Subscription {Reference} was created concurrently; returning the existing record.", subscriptionReference);
                return new SubscriptionResult(ToSubscriptionDto(raced), Created: false);
            }

            _logger.LogInformation("Created Maxio subscription {SubscriptionId} for reference {Reference}.", subscription.Id, subscriptionReference);
            return new SubscriptionResult(ToSubscriptionDto(subscription), Created: true);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionDto>> GetMySubscriptionsAsync(
        CustomerIdentity customer,
        CancellationToken cancellationToken)
    {
        var maxioCustomer = await _maxio.FindCustomerByReferenceAsync(customer.Reference, cancellationToken);
        if (maxioCustomer is null)
        {
            return Array.Empty<SubscriptionDto>();
        }

        var subscriptions = await _maxio.ListCustomerSubscriptionsAsync(maxioCustomer.Id, cancellationToken);

        return subscriptions
            .OrderByDescending(subscription => subscription.CreatedAt ?? DateTimeOffset.MinValue)
            .Select(ToSubscriptionDto)
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(CustomerIdentity customer, CancellationToken cancellationToken)
    {
        var existing = await _maxio.FindCustomerByReferenceAsync(customer.Reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        var gate = OperationGates.GetOrAdd($"customer:{customer.Reference}", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);

        try
        {
            // Re-check after acquiring the gate: another request may have created it.
            existing = await _maxio.FindCustomerByReferenceAsync(customer.Reference, cancellationToken);
            if (existing is not null)
            {
                return existing;
            }

            try
            {
                return await _maxio.CreateCustomerAsync(new MaxioCreateCustomerRequest
                {
                    Customer = new MaxioCreateCustomerAttributes
                    {
                        FirstName = customer.FirstName,
                        LastName = customer.LastName,
                        Email = customer.Email,
                        Reference = customer.Reference
                    }
                }, cancellationToken);
            }
            catch (MaxioApiException ex) when (ex.StatusCode == (int)HttpStatusCode.UnprocessableEntity)
            {
                var raced = await _maxio.FindCustomerByReferenceAsync(customer.Reference, cancellationToken);
                if (raced is not null)
                {
                    return raced;
                }

                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<IReadOnlyList<MaxioProduct>> GetConfiguredPlansAsync(CancellationToken cancellationToken)
    {
        var familyHandle = _settings.Value.ProductFamilyHandle;
        if (string.IsNullOrWhiteSpace(familyHandle))
        {
            throw new InvalidOperationException("Maxio:ProductFamilyHandle must be configured to list subscription plans.");
        }

        var cacheKey = $"maxio:subscription-plans:{familyHandle}";
        var plans = await _cache.GetOrCreateAsync(cacheKey, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = PlansCacheDuration;

            var family = (await _maxio.ListProductFamiliesAsync(cancellationToken))
                .FirstOrDefault(candidate => string.Equals(candidate.Handle, familyHandle, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"Maxio product family '{familyHandle}' was not found on the configured site.");

            var products = await _maxio.ListProductsAsync(cancellationToken);

            return (IReadOnlyList<MaxioProduct>)products
                .Where(product => product.ArchivedAt is null
                    && !string.IsNullOrWhiteSpace(product.Handle)
                    && product.ProductFamily?.Id == family.Id)
                .ToList();
        });

        return plans ?? Array.Empty<MaxioProduct>();
    }

    private static SubscriptionPlanDto ToPlanDto(MaxioProduct product) => new()
    {
        Id = product.Id,
        Handle = product.Handle ?? string.Empty,
        Name = product.Name ?? product.Handle ?? string.Empty,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit,
        RequiresPaymentProfile = product.RequireCreditCard
    };

    private static SubscriptionDto ToSubscriptionDto(MaxioSubscription subscription) => new()
    {
        Id = subscription.Id,
        Reference = subscription.Reference,
        State = subscription.State ?? string.Empty,
        PlanHandle = subscription.Product?.Handle ?? string.Empty,
        PlanName = subscription.Product?.Name ?? subscription.Product?.Handle ?? string.Empty,
        PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0,
        Currency = subscription.Currency,
        BillingInterval = subscription.Product?.Interval,
        BillingIntervalUnit = subscription.Product?.IntervalUnit,
        PaymentCollectionMethod = subscription.PaymentCollectionMethod,
        NextBillingDate = subscription.CurrentPeriodEndsAt ?? subscription.NextAssessmentAt,
        ActivatedAt = subscription.ActivatedAt
    };
}
