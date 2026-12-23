using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Orchestrates subscriptions against the billing system of record. No local copy is kept: customers and
/// subscriptions carry deterministic references which the billing system guarantees to be unique, so
/// idempotency holds across double-clicks, retries, restarts and multiple application instances.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const int MAX_ATTEMPTS = 4;
    private static readonly TimeSpan _retryDelay = TimeSpan.FromMilliseconds(300);

    private readonly IBillingGateway _billingGateway;
    private readonly ISubscriberDirectory _subscriberDirectory;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billingGateway,
        ISubscriberDirectory subscriberDirectory,
        IAppLogger<SubscriptionService> logger)
    {
        _billingGateway = billingGateway;
        _subscriberDirectory = subscriberDirectory;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default) =>
        _billingGateway.ListPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<CustomerSubscription>> GetSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
    {
        var subscriber = await GetSubscriberAsync(userName);

        var customerId = await _billingGateway.FindCustomerIdAsync(subscriber.CustomerReference, cancellationToken);
        if (customerId is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billingGateway.ListSubscriptionsAsync(customerId.Value, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        var subscriber = await GetSubscriberAsync(userName);

        // Validate the plan first so that a bad request leaves nothing behind in the billing system.
        var plan = await _billingGateway.FindPlanAsync(planHandle, cancellationToken)
            ?? throw new SubscriptionPlanNotFoundException(planHandle);
        if (plan.RequiresPaymentMethod)
        {
            throw new PaymentMethodRequiredException(plan.Handle);
        }

        var customerId = await EnsureCustomerAsync(subscriber, cancellationToken);
        return await EnsureSubscriptionAsync(subscriber, customerId, plan, cancellationToken);
    }

    private async Task<Subscriber> GetSubscriberAsync(string userName) =>
        await _subscriberDirectory.FindAsync(userName) ?? throw new SubscriberNotFoundException();

    private async Task<long> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var customerId = await _billingGateway.FindCustomerIdAsync(subscriber.CustomerReference, cancellationToken);
            if (customerId is not null)
            {
                return customerId.Value;
            }

            try
            {
                return await _billingGateway.CreateCustomerAsync(subscriber, cancellationToken);
            }
            catch (Exception ex) when (ShouldReconcile(ex, attempt))
            {
                _logger.LogWarning("Reconciling customer {0} after attempt {1}: {2}", subscriber.CustomerReference, attempt, ex.Message);
                await Task.Delay(_retryDelay * attempt, cancellationToken);
            }
        }
    }

    private async Task<SubscribeResult> EnsureSubscriptionAsync(Subscriber subscriber, long customerId, SubscriptionPlan plan,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var subscriptions = await _billingGateway.ListSubscriptionsAsync(customerId, cancellationToken);
            var current = subscriptions.FirstOrDefault(s => !s.HasEnded &&
                string.Equals(s.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase));
            if (current is { IsBeingCreated: true } && attempt < MAX_ATTEMPTS)
            {
                // A concurrent request is creating it. Wait, so that we can report the real state and billing date.
                await Task.Delay(_retryDelay * attempt, cancellationToken);
                continue;
            }

            if (current is not null)
            {
                return new SubscribeResult(current, Created: false);
            }

            var reference = NextReference(subscriber, plan, subscriptions);
            try
            {
                var created = await _billingGateway.CreateSubscriptionAsync(customerId, plan.Handle, reference, cancellationToken);
                _logger.LogInformation("Created subscription {0} ({1}) in state {2}", created.Id, reference, created.State);
                return new SubscribeResult(created, Created: true);
            }
            catch (Exception ex) when (ShouldReconcile(ex, attempt))
            {
                _logger.LogWarning("Reconciling subscription {0} after attempt {1}: {2}", reference, attempt, ex.Message);
                await Task.Delay(_retryDelay * attempt, cancellationToken);
            }
        }
    }

    /// <summary>
    /// The first reference not yet used by this subscriber for this plan. Concurrent requests see the same history
    /// and so compute the same reference, of which the billing system accepts only one. The sequence number exists
    /// because a reference stays taken after cancellation, yet a former subscriber must be able to come back.
    /// </summary>
    private static string NextReference(Subscriber subscriber, SubscriptionPlan plan, IReadOnlyList<CustomerSubscription> subscriptions)
    {
        var used = subscriptions.Select(s => s.Reference).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sequence = 1;
        string reference;
        do
        {
            reference = $"{subscriber.CustomerReference}:{plan.Handle}:{sequence++}";
        } while (used.Contains(reference));

        return reference;
    }

    /// <summary>
    /// Whether to look again and retry. Safe because the reference is unique: a lost race or a lost response shows up
    /// on the next lookup, and otherwise a repeated create cannot produce a duplicate. An unknown outcome is retried
    /// only once, to avoid piling requests onto a struggling billing system.
    /// </summary>
    private static bool ShouldReconcile(Exception exception, int attempt) => exception switch
    {
        BillingRequestRejectedException { IsDuplicateReference: true } => attempt < MAX_ATTEMPTS,
        BillingProviderException { IsOutcomeUnknown: true } => attempt == 1,
        _ => false
    };
}
