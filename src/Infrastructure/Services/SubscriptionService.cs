using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Services;

public class SubscriptionService : ISubscriptionService
{
    private const int MaxReferenceLength = 255;

    private readonly IMaxioBillingClient _maxioClient;
    private readonly ISubscriptionLockProvider _lockProvider;
    private readonly ILogger<SubscriptionService> _logger;

    public SubscriptionService(
        IMaxioBillingClient maxioClient,
        ISubscriptionLockProvider lockProvider,
        ILogger<SubscriptionService> logger)
    {
        _maxioClient = maxioClient;
        _lockProvider = lockProvider;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> GetAvailablePlansAsync(CancellationToken cancellationToken = default)
    {
        return _maxioClient.GetPlansAsync(cancellationToken);
    }

    public async Task<SubscriptionInfo> SubscribeAsync(BillingCustomer customer, string planHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(customer.Reference))
        {
            throw new ArgumentException("Customer reference is required.", nameof(customer));
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("Plan handle is required.", nameof(planHandle));
        }

        var requestedPlanHandle = planHandle.Trim();
        var plans = await _maxioClient.GetPlansAsync(cancellationToken).ConfigureAwait(false);
        var plan = plans.FirstOrDefault(candidate =>
            string.Equals(candidate.Handle, requestedPlanHandle, StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            throw new SubscriptionPlanNotFoundException(requestedPlanHandle);
        }

        using var lease = await _lockProvider.AcquireAsync(customer.Reference, cancellationToken).ConfigureAwait(false);

        var maxioCustomer = await GetOrCreateCustomerAsync(customer, cancellationToken).ConfigureAwait(false);
        var existingSubscriptions = await _maxioClient.ListCustomerSubscriptionsAsync(maxioCustomer.Id, cancellationToken).ConfigureAwait(false);
        var existing = existingSubscriptions.FirstOrDefault(subscription => IsActiveForPlan(subscription, plan.Handle));
        if (existing is not null)
        {
            _logger.LogInformation(
                "Returning existing subscription {SubscriptionId} for customer {CustomerId} and plan {PlanHandle}.",
                existing.Id,
                maxioCustomer.Id,
                plan.Handle);
            return existing;
        }

        var subscriptionReference = BillingReferences.ForSubscription(customer.Reference, plan.Handle);
        var existingByReference = await _maxioClient.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken).ConfigureAwait(false);
        if (existingByReference is not null)
        {
            if (IsActiveForPlan(existingByReference, plan.Handle))
            {
                return existingByReference;
            }

            subscriptionReference = BuildUniqueSubscriptionReference(subscriptionReference);
        }

        try
        {
            return await _maxioClient
                .CreateSubscriptionAsync(maxioCustomer.Id, plan.Handle, subscriptionReference, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (MaxioApiException exception) when (exception.IsDuplicateReference)
        {
            var concurrentSubscription = await _maxioClient
                .FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken)
                .ConfigureAwait(false);
            if (concurrentSubscription is not null)
            {
                return concurrentSubscription;
            }

            throw;
        }
    }

    public async Task<IReadOnlyList<SubscriptionInfo>> GetSubscriptionsAsync(string customerReference, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(customerReference))
        {
            return Array.Empty<SubscriptionInfo>();
        }

        var customer = await _maxioClient.FindCustomerByReferenceAsync(customerReference, cancellationToken).ConfigureAwait(false);
        if (customer is null)
        {
            return Array.Empty<SubscriptionInfo>();
        }

        var subscriptions = await _maxioClient.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken).ConfigureAwait(false);
        return subscriptions
            .OrderByDescending(subscription => subscription.CreatedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(subscription => subscription.Id)
            .ToList();
    }

    private async Task<MaxioCustomerInfo> GetOrCreateCustomerAsync(BillingCustomer customer, CancellationToken cancellationToken)
    {
        var existing = await _maxioClient.FindCustomerByReferenceAsync(customer.Reference, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            return await _maxioClient.CreateCustomerAsync(customer, cancellationToken).ConfigureAwait(false);
        }
        catch (MaxioApiException exception) when (exception.IsDuplicateReference)
        {
            return await _maxioClient.FindCustomerByReferenceAsync(customer.Reference, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException(
                    $"Maxio customer with reference '{customer.Reference}' could not be loaded after a duplicate reference response.",
                    exception);
        }
    }

    private static bool IsActiveForPlan(SubscriptionInfo subscription, string planHandle)
    {
        return string.Equals(subscription.PlanHandle, planHandle, StringComparison.OrdinalIgnoreCase) &&
               !IsTerminalState(subscription.State);
    }

    private static bool IsTerminalState(string state)
    {
        return string.Equals(state, "canceled", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(state, "expired", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(state, "failed_to_create", StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildUniqueSubscriptionReference(string baseReference)
    {
        var candidate = $"{baseReference}:{Guid.NewGuid():N}";
        if (candidate.Length <= MaxReferenceLength)
        {
            return candidate;
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(baseReference))).ToLowerInvariant();
        return $"eshop:{hash}";
    }
}
