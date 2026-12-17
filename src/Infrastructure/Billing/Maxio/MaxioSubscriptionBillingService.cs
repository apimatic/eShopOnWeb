using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    private const string PaymentCollectionMethod = "remittance";
    private static readonly TimeSpan CatalogCacheDuration = TimeSpan.FromSeconds(60);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> EnrollmentLocks = new(StringComparer.Ordinal);

    private readonly IMaxioApiClient _apiClient;
    private readonly IOptions<MaxioOptions> _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        IMaxioApiClient apiClient,
        IOptions<MaxioOptions> options,
        IMemoryCache cache,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _apiClient = apiClient;
        _options = options;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetAvailablePlansAsync(CancellationToken cancellationToken = default)
    {
        var familyHandle = _options.Value.GetProductFamilyHandle();
        var cacheKey = PlanCacheKey(familyHandle);

        if (_cache.TryGetValue<IReadOnlyList<SubscriptionPlan>>(cacheKey, out var cached) && cached is not null)
        {
            return cached;
        }

        var plans = await LoadPlansAsync(familyHandle, cancellationToken).ConfigureAwait(false);
        _cache.Set(cacheKey, plans, CatalogCacheDuration);
        return plans;
    }

    public async Task<SubscriptionEnrollmentResult> SubscribeAsync(
        string userReference,
        string userEmail,
        string planHandle,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userReference))
        {
            throw new ArgumentException("A user reference is required.", nameof(userReference));
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("A plan handle is required.", nameof(planHandle));
        }

        var normalizedReference = NormalizeReference(userReference);
        var normalizedPlanHandle = planHandle.Trim();
        var enrollmentLock = EnrollmentLocks.GetOrAdd(normalizedReference, _ => new SemaphoreSlim(1, 1));

        await enrollmentLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var plan = await FindPlanAsync(normalizedPlanHandle, cancellationToken).ConfigureAwait(false);
            if (plan is null)
            {
                throw new SubscriptionPlanNotFoundException(normalizedPlanHandle);
            }

            var customer = await EnsureCustomerAsync(normalizedReference, userEmail, cancellationToken).ConfigureAwait(false);
            var existingSubscriptions = await _apiClient
                .GetCustomerSubscriptionsAsync(customer.Id, cancellationToken)
                .ConfigureAwait(false);

            var existingSubscription = existingSubscriptions.FirstOrDefault(subscription =>
                string.Equals(subscription.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase) &&
                !IsTerminalState(subscription.State));

            if (existingSubscription is not null)
            {
                return new SubscriptionEnrollmentResult(
                    MapSubscription(existingSubscription, customer.Id),
                    AlreadyExisted: true);
            }

            var createdSubscription = await _apiClient.CreateSubscriptionAsync(
                new MaxioSubscriptionCreateRequest(plan.Handle, customer.Id, PaymentCollectionMethod),
                cancellationToken).ConfigureAwait(false);

            _logger.LogInformation(
                "Enrolled Maxio customer {CustomerId} in subscription {SubscriptionId} on plan {PlanHandle}.",
                customer.Id,
                createdSubscription.Id,
                plan.Handle);

            return new SubscriptionEnrollmentResult(
                MapSubscription(createdSubscription, customer.Id),
                AlreadyExisted: false);
        }
        finally
        {
            enrollmentLock.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionSummary>> GetSubscriptionsAsync(
        string userReference,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userReference))
        {
            return Array.Empty<SubscriptionSummary>();
        }

        var normalizedReference = NormalizeReference(userReference);
        var customer = await _apiClient
            .LookupCustomerAsync(normalizedReference, cancellationToken)
            .ConfigureAwait(false);

        if (customer is null)
        {
            return Array.Empty<SubscriptionSummary>();
        }

        var subscriptions = await _apiClient
            .GetCustomerSubscriptionsAsync(customer.Id, cancellationToken)
            .ConfigureAwait(false);

        return subscriptions
            .Select(subscription => MapSubscription(subscription, customer.Id))
            .OrderByDescending(subscription => subscription.CreatedAt)
            .ThenByDescending(subscription => subscription.Id)
            .ToList();
    }

    private async Task<SubscriptionPlan?> FindPlanAsync(string planHandle, CancellationToken cancellationToken)
    {
        var plans = await GetAvailablePlansAsync(cancellationToken).ConfigureAwait(false);
        var plan = plans.FirstOrDefault(candidate =>
            string.Equals(candidate.Handle, planHandle, StringComparison.OrdinalIgnoreCase));

        if (plan is not null)
        {
            return plan;
        }

        _cache.Remove(PlanCacheKey(_options.Value.GetProductFamilyHandle()));
        plans = await GetAvailablePlansAsync(cancellationToken).ConfigureAwait(false);

        return plans.FirstOrDefault(candidate =>
            string.Equals(candidate.Handle, planHandle, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<IReadOnlyList<SubscriptionPlan>> LoadPlansAsync(
        string familyHandle,
        CancellationToken cancellationToken)
    {
        var families = await _apiClient.GetProductFamiliesAsync(cancellationToken).ConfigureAwait(false);
        var family = families.FirstOrDefault(candidate =>
            candidate.ArchivedAt is null &&
            string.Equals(candidate.Handle, familyHandle, StringComparison.OrdinalIgnoreCase));

        if (family is null)
        {
            throw new MaxioConfigurationException($"Maxio product family '{familyHandle}' was not found.");
        }

        var products = await _apiClient.GetProductsAsync(family.Id, cancellationToken).ConfigureAwait(false);

        return products
            .Where(product => product.ArchivedAt is null)
            .Select(MapPlan)
            .OrderBy(plan => plan.PriceInCents)
            .ThenBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(
        string reference,
        string? email,
        CancellationToken cancellationToken)
    {
        var existingCustomer = await _apiClient
            .LookupCustomerAsync(reference, cancellationToken)
            .ConfigureAwait(false);

        if (existingCustomer is not null)
        {
            return existingCustomer;
        }

        var normalizedEmail = string.IsNullOrWhiteSpace(email) ? reference : email.Trim();
        var localPart = normalizedEmail.Split('@', 2)[0];
        var firstName = string.IsNullOrWhiteSpace(localPart) ? "eShop" : localPart;

        try
        {
            var createdCustomer = await _apiClient.CreateCustomerAsync(
                new MaxioCustomerCreateRequest(firstName, "Customer", normalizedEmail, reference),
                cancellationToken).ConfigureAwait(false);

            _logger.LogInformation("Created Maxio customer {CustomerId}.", createdCustomer.Id);
            return createdCustomer;
        }
        catch (MaxioApiException exception) when (exception.UpstreamStatusCode == 422)
        {
            var racedCustomer = await _apiClient
                .LookupCustomerAsync(reference, cancellationToken)
                .ConfigureAwait(false);

            if (racedCustomer is not null)
            {
                return racedCustomer;
            }

            throw;
        }
    }

    private static SubscriptionPlan MapPlan(MaxioProduct product)
    {
        return new SubscriptionPlan(
            product.Handle,
            product.Name,
            product.Description,
            product.PriceInCents,
            product.PriceInCents / 100m,
            product.Interval,
            product.IntervalUnit,
            product.ProductPricePointId,
            product.RequireCreditCard);
    }

    private static SubscriptionSummary MapSubscription(MaxioSubscription subscription, long customerId)
    {
        var product = subscription.Product;
        var priceInCents = subscription.ProductPriceInCents > 0
            ? subscription.ProductPriceInCents
            : product?.PriceInCents ?? 0;

        return new SubscriptionSummary(
            subscription.Id,
            customerId,
            product?.Handle ?? string.Empty,
            product?.Name ?? string.Empty,
            priceInCents,
            priceInCents / 100m,
            product?.Interval ?? 0,
            product?.IntervalUnit ?? string.Empty,
            subscription.State,
            subscription.NextAssessmentAt,
            subscription.CurrentPeriodEndsAt,
            subscription.CreatedAt,
            subscription.PaymentCollectionMethod);
    }

    private static bool IsTerminalState(string? state)
    {
        return string.Equals(state, "canceled", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(state, "expired", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeReference(string userReference)
    {
        return userReference.Trim().ToLowerInvariant();
    }

    private static string PlanCacheKey(string familyHandle)
    {
        return $"maxio:plans:{familyHandle.Trim().ToLowerInvariant()}";
    }
}
