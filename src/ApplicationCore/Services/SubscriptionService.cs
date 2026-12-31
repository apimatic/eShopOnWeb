using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <remarks>
/// No user/subscription mapping is stored locally. The billing system enforces that references are unique, so
/// deriving them from the shopper makes the operations idempotent across retries, restarts and application instances.
/// </remarks>
public class SubscriptionService : ISubscriptionService
{
    // Keeps this application's references apart from those of other applications sharing the billing site.
    private const string REFERENCE_PREFIX = "eshoponweb";
    private const int MAX_ATTEMPTS = 5;
    private static readonly TimeSpan _conflictDelay = TimeSpan.FromMilliseconds(500);

    private readonly IBillingGateway _billingGateway;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billingGateway, IAppLogger<SubscriptionService> logger)
    {
        _billingGateway = billingGateway;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
        => _billingGateway.ListPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        Guard.Against.Null(subscriber, nameof(subscriber));

        var customerId = await _billingGateway.FindCustomerIdAsync(CustomerReference(subscriber), cancellationToken);
        if (customerId is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billingGateway.ListSubscriptionsAsync(customerId.Value, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default)
    {
        Guard.Against.Null(subscriber, nameof(subscriber));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        // Only plans of the configured catalog can be subscribed to, not every product of the billing site.
        var plans = await _billingGateway.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new BillingException(BillingError.PlanNotFound, "The requested subscription plan does not exist.");

        // The billing system does not enforce this for invoiced subscriptions, which is what we create.
        if (plan.RequiresPaymentMethod)
        {
            throw new BillingException(BillingError.PaymentMethodRequired,
                "This plan requires a payment method, which cannot be provided here. Please choose another plan.");
        }

        var customerId = await EnsureCustomerAsync(subscriber, cancellationToken);

        for (var attempt = 1; attempt <= MAX_ATTEMPTS; attempt++)
        {
            var subscriptions = await _billingGateway.ListSubscriptionsAsync(customerId, cancellationToken);
            var existing = subscriptions.FirstOrDefault(s => !s.HasEnded
                && string.Equals(s.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase));
            if (existing is { IsBeingCreated: true } && attempt < MAX_ATTEMPTS)
            {
                // A concurrent request is about to finish; wait for the final state and billing date.
                await Task.Delay(_conflictDelay, cancellationToken);
                continue;
            }

            if (existing is not null)
            {
                return new SubscribeResult(existing, Created: false);
            }

            try
            {
                var created = await _billingGateway.CreateSubscriptionAsync(
                    NextSubscriptionReference(customerId, plan.Handle, subscriptions), customerId, plan.Handle, cancellationToken);
                _logger.LogInformation("Created subscription {0} to plan {1} for billing customer {2}.", created.Id, plan.Handle, customerId);
                return new SubscribeResult(created, Created: true);
            }
            catch (BillingException ex) when (ex.Error == BillingError.ReferenceTaken)
            {
                // A concurrent or earlier, seemingly failed, request got there first. Pick up what it created.
                _logger.LogInformation("Subscription to plan {0} for billing customer {1} is already being created.", plan.Handle, customerId);
            }

            // The winning request may still be in flight and its subscription not listed yet.
            if (attempt < MAX_ATTEMPTS)
            {
                await Task.Delay(_conflictDelay, cancellationToken);
            }
        }

        throw new BillingException(BillingError.InProgress,
            "Your subscription to this plan is already being processed. Please check your subscriptions in a moment.");
    }

    private async Task<long> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(subscriber);
        for (var attempt = 1; attempt <= MAX_ATTEMPTS; attempt++)
        {
            var customerId = await _billingGateway.FindCustomerIdAsync(reference, cancellationToken);
            if (customerId is not null)
            {
                return customerId.Value;
            }

            try
            {
                customerId = await _billingGateway.CreateCustomerAsync(reference, subscriber, cancellationToken);
                _logger.LogInformation("Created billing customer {0}.", customerId.Value);
                return customerId.Value;
            }
            catch (BillingException ex) when (ex.Error == BillingError.ReferenceTaken)
            {
                _logger.LogInformation("The billing customer is already being created by another request.");
            }

            if (attempt < MAX_ATTEMPTS)
            {
                await Task.Delay(_conflictDelay, cancellationToken);
            }
        }

        throw new BillingException(BillingError.InProgress,
            "Your billing account is still being set up. Please try again in a moment.");
    }

    // User names are case-insensitive in ASP.NET Core Identity, and tokens carry them as typed at sign-in.
    private static string CustomerReference(Subscriber subscriber)
        => $"{REFERENCE_PREFIX}:{subscriber.UserName.Trim().ToLowerInvariant()}";

    // An ended subscription keeps its reference, so signing up again needs a new one. Concurrent requests see the
    // same history and therefore arrive at the same reference, of which the billing system accepts only one.
    private static string NextSubscriptionReference(long customerId, string planHandle, IEnumerable<CustomerSubscription> history)
    {
        var taken = history.Select(s => s.Reference).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sequence = 1;
        string reference;
        do
        {
            reference = $"{REFERENCE_PREFIX}:{customerId}:{planHandle}:{sequence++}";
        } while (taken.Contains(reference));

        return reference;
    }
}
