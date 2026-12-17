using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class SubscriptionBillingService : ISubscriptionBillingService
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> UserLocks = new(StringComparer.Ordinal);
    private static readonly HashSet<string> InactiveStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired",
        "failed_to_create",
        "trial_ended"
    };

    private readonly IMaxioClient _maxioClient;
    private readonly ILogger<SubscriptionBillingService> _logger;

    public SubscriptionBillingService(IMaxioClient maxioClient, ILogger<SubscriptionBillingService> logger)
    {
        _maxioClient = maxioClient;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        return _maxioClient.GetProductsForFamilyAsync(cancellationToken);
    }

    public async Task<SubscriptionEnrollmentResult> SubscribeAsync(
        BillingCustomer customer,
        string planHandle,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("A plan handle is required.", nameof(planHandle));
        }

        var normalizedPlanHandle = planHandle.Trim();
        var userLock = UserLocks.GetOrAdd(customer.UserId, _ => new SemaphoreSlim(1, 1));

        await userLock.WaitAsync(cancellationToken);
        try
        {
            var plans = await _maxioClient.GetProductsForFamilyAsync(cancellationToken);
            var plan = plans.FirstOrDefault(candidate =>
                string.Equals(candidate.Handle, normalizedPlanHandle, StringComparison.OrdinalIgnoreCase));

            if (plan is null)
            {
                throw new SubscriptionPlanNotFoundException(
                    $"Subscription plan '{normalizedPlanHandle}' is not available.");
            }

            var customerId = await EnsureCustomerAsync(customer, cancellationToken);
            var existingSubscriptions = await _maxioClient.GetSubscriptionsForCustomerAsync(customerId, cancellationToken);
            var activeSubscription = existingSubscriptions.FirstOrDefault(IsActive);

            if (activeSubscription is not null)
            {
                if (string.Equals(activeSubscription.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogInformation(
                        "User {UserId} already has active Maxio subscription {SubscriptionId} on plan {PlanHandle}; returning it.",
                        customer.UserId,
                        activeSubscription.Id,
                        plan.Handle);
                    return new SubscriptionEnrollmentResult(activeSubscription, false);
                }

                throw new SubscriptionConflictException(
                    $"User already has an active subscription to plan '{activeSubscription.PlanHandle}'.");
            }

            try
            {
                var created = await _maxioClient.CreateSubscriptionAsync(
                    customerId,
                    plan.Handle,
                    customer.Reference,
                    cancellationToken);

                _logger.LogInformation(
                    "Created Maxio subscription {SubscriptionId} for user {UserId} on plan {PlanHandle}.",
                    created.Id,
                    customer.UserId,
                    plan.Handle);

                return new SubscriptionEnrollmentResult(created, true);
            }
            catch (MaxioApiException exception) when (exception.StatusCode == 422)
            {
                var subscriptionsAfterFailure = await _maxioClient.GetSubscriptionsForCustomerAsync(customerId, cancellationToken);
                var racedSubscription = subscriptionsAfterFailure.FirstOrDefault(subscription =>
                    IsActive(subscription) &&
                    string.Equals(subscription.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase));

                if (racedSubscription is not null)
                {
                    return new SubscriptionEnrollmentResult(racedSubscription, false);
                }

                throw;
            }
        }
        finally
        {
            userLock.Release();
        }
    }

    public async Task<IReadOnlyList<SubscriptionInfo>> GetSubscriptionsAsync(
        BillingCustomer customer,
        CancellationToken cancellationToken = default)
    {
        var customerId = await _maxioClient.FindCustomerIdByReferenceAsync(customer.Reference, cancellationToken);
        if (!customerId.HasValue)
        {
            return Array.Empty<SubscriptionInfo>();
        }

        return await _maxioClient.GetSubscriptionsForCustomerAsync(customerId.Value, cancellationToken);
    }

    private async Task<int> EnsureCustomerAsync(BillingCustomer customer, CancellationToken cancellationToken)
    {
        var existingCustomerId = await _maxioClient.FindCustomerIdByReferenceAsync(customer.Reference, cancellationToken);
        if (existingCustomerId.HasValue)
        {
            return existingCustomerId.Value;
        }

        try
        {
            var createdCustomerId = await _maxioClient.CreateCustomerAsync(customer, cancellationToken);
            _logger.LogInformation(
                "Created Maxio customer {CustomerId} for user {UserId}.",
                createdCustomerId,
                customer.UserId);
            return createdCustomerId;
        }
        catch (MaxioApiException exception) when (exception.StatusCode == 422)
        {
            var racedCustomerId = await _maxioClient.FindCustomerIdByReferenceAsync(customer.Reference, cancellationToken);
            if (racedCustomerId.HasValue)
            {
                return racedCustomerId.Value;
            }

            throw;
        }
    }

    private static bool IsActive(SubscriptionInfo subscription)
    {
        return !string.IsNullOrWhiteSpace(subscription.State) && !InactiveStates.Contains(subscription.State);
    }
}
