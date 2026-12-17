using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Concurrent;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioSubscriptionBillingService : ISubscriptionBillingService
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> CustomerLocks = new(StringComparer.Ordinal);
    private static readonly HashSet<string> NonLiveStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create",
        "on_hold",
        "suspended",
        "trial_ended"
    };

    private readonly MaxioApiClient _apiClient;
    private readonly MaxioOptions _options;
    private readonly ILogger<MaxioSubscriptionBillingService> _logger;

    public MaxioSubscriptionBillingService(
        MaxioApiClient apiClient,
        IOptions<MaxioOptions> options,
        ILogger<MaxioSubscriptionBillingService> logger)
    {
        _apiClient = apiClient;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetAvailablePlansAsync(CancellationToken cancellationToken = default)
    {
        EnsureProductFamilyConfigured();

        var products = await _apiClient.ListProductsAsync(cancellationToken);
        return products
            .Where(product => product.ArchivedAt is null)
            .Where(product => string.Equals(product.ProductFamily?.Handle, _options.ProductFamilyHandle, StringComparison.OrdinalIgnoreCase))
            .Where(product => !string.IsNullOrWhiteSpace(product.Handle))
            .Select(MapPlan)
            .OrderBy(plan => plan.PriceInCents)
            .ThenBy(plan => plan.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<SubscriptionDetails>> GetSubscriptionsAsync(
        BillingCustomerIdentity customer,
        CancellationToken cancellationToken = default)
    {
        EnsureProductFamilyConfigured();

        var maxioCustomer = await _apiClient.FindCustomerByReferenceAsync(customer.Reference, cancellationToken);
        if (maxioCustomer is null)
        {
            return Array.Empty<SubscriptionDetails>();
        }

        var subscriptions = await _apiClient.ListSubscriptionsForCustomerAsync(maxioCustomer.Id, cancellationToken);
        return subscriptions
            .OrderByDescending(subscription => subscription.CreatedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(subscription => subscription.Id)
            .Select(subscription => MapSubscription(subscription, null))
            .ToList();
    }

    public async Task<SubscribeOutcome> SubscribeAsync(
        BillingCustomerIdentity customer,
        string? planHandle,
        int? planId,
        CancellationToken cancellationToken = default)
    {
        EnsureProductFamilyConfigured();

        if (string.IsNullOrWhiteSpace(planHandle) && !planId.HasValue)
        {
            throw new SubscriptionBillingException("A plan handle or plan id is required.", 400, "plan_required");
        }

        var gate = CustomerLocks.GetOrAdd(customer.Reference, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var plans = await GetAvailablePlansAsync(cancellationToken);
            var plan = plans.FirstOrDefault(candidate =>
                (!string.IsNullOrWhiteSpace(planHandle) && string.Equals(candidate.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase))
                || (planId.HasValue && candidate.Id == planId.Value));

            if (plan is null)
            {
                throw new SubscriptionPlanNotFoundException(planHandle ?? planId?.ToString() ?? string.Empty);
            }

            var maxioCustomer = await EnsureCustomerAsync(customer, cancellationToken);
            var existingSubscriptions = await _apiClient.ListSubscriptionsForCustomerAsync(maxioCustomer.Id, cancellationToken);
            var liveSubscriptions = existingSubscriptions.Where(subscription => IsLive(subscription.State)).ToList();

            var existingSamePlan = liveSubscriptions.FirstOrDefault(subscription =>
                string.Equals(subscription.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase));

            if (existingSamePlan is not null)
            {
                _logger.LogInformation(
                    "Customer {CustomerId} already has subscription {SubscriptionId} for plan {PlanHandle}; returning existing subscription.",
                    maxioCustomer.Id, existingSamePlan.Id, plan.Handle);
                return new SubscribeOutcome(MapSubscription(existingSamePlan, plan), false);
            }

            if (liveSubscriptions.Count > 0)
            {
                var existing = liveSubscriptions[0];
                var existingPlan = existing.Product?.Handle ?? existing.Product?.Name ?? "unknown plan";
                throw new ActiveSubscriptionConflictException(
                    $"Customer already has a live subscription to '{existingPlan}' (state '{existing.State}').");
            }

            MaxioSubscription created;
            try
            {
                created = await _apiClient.CreateSubscriptionAsync(plan.Handle, maxioCustomer.Id, cancellationToken);
            }
            catch (MaxioApiException exception) when (exception.StatusCode == 422)
            {
                var subscriptionsAfterFailure = await _apiClient.ListSubscriptionsForCustomerAsync(maxioCustomer.Id, cancellationToken);
                var existingAfterFailure = subscriptionsAfterFailure
                    .Where(subscription => IsLive(subscription.State))
                    .FirstOrDefault(subscription => string.Equals(subscription.Product?.Handle, plan.Handle, StringComparison.OrdinalIgnoreCase));

                if (existingAfterFailure is not null)
                {
                    return new SubscribeOutcome(MapSubscription(existingAfterFailure, plan), false);
                }

                throw new SubscriptionBillingException(
                    $"Maxio rejected the subscription: {exception.Message}", 422, "subscription_rejected", exception);
            }

            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} for customer {CustomerId} on plan {PlanHandle}.",
                created.Id, maxioCustomer.Id, plan.Handle);
            return new SubscribeOutcome(MapSubscription(created, plan), true);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(BillingCustomerIdentity customer, CancellationToken cancellationToken)
    {
        var existing = await _apiClient.FindCustomerByReferenceAsync(customer.Reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            var created = await _apiClient.CreateCustomerAsync(
                new MaxioCreateCustomer
                {
                    FirstName = customer.FirstName,
                    LastName = customer.LastName,
                    Email = customer.Email,
                    Reference = customer.Reference
                },
                cancellationToken);

            _logger.LogInformation("Created Maxio customer {CustomerId} for reference {Reference}.", created.Id, customer.Reference);
            return created;
        }
        catch (MaxioApiException exception) when (exception.StatusCode == 422)
        {
            var existingAfterConflict = await _apiClient.FindCustomerByReferenceAsync(customer.Reference, cancellationToken);
            if (existingAfterConflict is not null)
            {
                return existingAfterConflict;
            }

            throw new SubscriptionBillingException(
                $"Maxio rejected the customer: {exception.Message}", 422, "customer_rejected", exception);
        }
    }

    private void EnsureProductFamilyConfigured()
    {
        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new SubscriptionBillingException(
                "Maxio billing is not configured: set Maxio:ProductFamilyHandle.", 500, "billing_not_configured");
        }
    }

    private static bool IsLive(string? state)
    {
        return !string.IsNullOrWhiteSpace(state) && !NonLiveStates.Contains(state);
    }

    private static SubscriptionPlan MapPlan(MaxioProduct product)
    {
        return new SubscriptionPlan(
            product.Id,
            product.Handle ?? string.Empty,
            product.Name,
            product.Description,
            product.PriceInCents,
            product.PriceInCents / 100m,
            product.Interval,
            product.IntervalUnit,
            product.DefaultProductPricePointId ?? product.ProductPricePointId,
            product.ProductPricePointHandle,
            product.RequireCreditCard,
            product.Taxable,
            product.ProductFamily?.Handle,
            product.ProductFamily?.Name);
    }

    private static SubscriptionDetails MapSubscription(MaxioSubscription subscription, SubscriptionPlan? fallbackPlan)
    {
        var product = subscription.Product;
        var priceInCents = subscription.ProductPriceInCents > 0
            ? subscription.ProductPriceInCents
            : product?.PriceInCents ?? 0;
        var nextAssessmentAt = subscription.NextAssessmentAt;
        var currentPeriodEndsAt = subscription.CurrentPeriodEndsAt;

        return new SubscriptionDetails(
            subscription.Id,
            subscription.Reference,
            subscription.State,
            product?.Id ?? fallbackPlan?.Id,
            product?.Handle ?? fallbackPlan?.Handle,
            product?.Name ?? fallbackPlan?.Name,
            product?.Description ?? fallbackPlan?.Description,
            priceInCents,
            priceInCents / 100m,
            product?.Interval ?? fallbackPlan?.Interval,
            product?.IntervalUnit ?? fallbackPlan?.IntervalUnit,
            nextAssessmentAt ?? currentPeriodEndsAt,
            nextAssessmentAt,
            currentPeriodEndsAt,
            subscription.CreatedAt,
            subscription.UpdatedAt,
            subscription.Customer?.Id,
            subscription.Customer?.Reference,
            subscription.PaymentCollectionMethod);
    }
}


