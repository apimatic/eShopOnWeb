using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Subscriptions;

public class MaxioSubscriptionService : IMaxioSubscriptionService
{
    private readonly IMaxioClient _maxioClient;
    private readonly IKeyedLockProvider _lockProvider;
    private readonly ILogger<MaxioSubscriptionService> _logger;

    public MaxioSubscriptionService(
        IMaxioClient maxioClient,
        IKeyedLockProvider lockProvider,
        ILogger<MaxioSubscriptionService> logger)
    {
        _maxioClient = maxioClient;
        _lockProvider = lockProvider;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        return _maxioClient.GetPlansAsync(cancellationToken);
    }

    public async Task<(CustomerSubscription Subscription, bool Created)> SubscribeAsync(
        SubscriptionCustomer customer,
        string planHandle,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new ArgumentException("A plan handle is required.", nameof(planHandle));
        }

        var plans = await _maxioClient.GetPlansAsync(cancellationToken).ConfigureAwait(false);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            throw new SubscriptionPlanNotFoundException(planHandle);
        }

        var subscriptionReference = BuildSubscriptionReference(customer.Reference, plan.Handle);

        using var lease = await _lockProvider.AcquireAsync(customer.Reference, cancellationToken).ConfigureAwait(false);

        var maxioCustomer = await EnsureCustomerAsync(customer, cancellationToken).ConfigureAwait(false);

        var existing = await _maxioClient.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            _logger.LogInformation(
                "Returning existing Maxio subscription {SubscriptionId} for user reference {CustomerReference} and plan {PlanHandle}.",
                existing.Id, customer.Reference, plan.Handle);
            return (existing, false);
        }

        try
        {
            var created = await _maxioClient.CreateSubscriptionAsync(
                maxioCustomer.Id, plan.Handle, subscriptionReference, cancellationToken).ConfigureAwait(false);

            _logger.LogInformation(
                "Created Maxio subscription {SubscriptionId} for customer {CustomerId} on plan {PlanHandle}.",
                created.Id, maxioCustomer.Id, plan.Handle);

            return (created, true);
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 422)
        {
            var raced = await _maxioClient.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken).ConfigureAwait(false);
            if (raced is not null)
            {
                return (raced, false);
            }

            throw;
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> GetMySubscriptionsAsync(
        SubscriptionCustomer customer,
        CancellationToken cancellationToken = default)
    {
        var maxioCustomer = await _maxioClient.FindCustomerByReferenceAsync(customer.Reference, cancellationToken).ConfigureAwait(false);
        if (maxioCustomer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _maxioClient.GetCustomerSubscriptionsAsync(maxioCustomer.Id, cancellationToken).ConfigureAwait(false);
        return subscriptions
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(s => s.Id)
            .ToList();
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(SubscriptionCustomer customer, CancellationToken cancellationToken)
    {
        var existing = await _maxioClient.FindCustomerByReferenceAsync(customer.Reference, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            var created = await _maxioClient.CreateCustomerAsync(customer, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Created Maxio customer {CustomerId} for user reference {CustomerReference}.", created.Id, customer.Reference);
            return created;
        }
        catch (MaxioApiException ex) when (ex.StatusCode == 422)
        {
            var raced = await _maxioClient.FindCustomerByReferenceAsync(customer.Reference, cancellationToken).ConfigureAwait(false);
            if (raced is not null)
            {
                return raced;
            }

            throw;
        }
    }

    private static string BuildSubscriptionReference(string customerReference, string planHandle)
    {
        return $"{customerReference}:{planHandle.ToLowerInvariant()}";
    }
}
