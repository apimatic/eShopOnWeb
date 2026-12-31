using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Enrolls shoppers in recurring plans. The billing provider is the only store: customers and subscriptions are
/// found again through references derived from the user, so there is no local mapping to lose or to drift.
/// </summary>
/// <remarks>
/// Duplicates are prevented by the provider refusing a reference it already knows, which holds for double-clicks,
/// retries after a timeout, and several application instances alike.
/// </remarks>
public class SubscriptionService : ISubscriptionService
{
    private const int MAX_SIGNUP_ATTEMPTS = 3;
    private const int MAX_PENDING_CHECKS = 10;

    private readonly IBillingProvider _billingProvider;
    private readonly IAppLogger<SubscriptionService> _logger;
    private readonly TimeSpan _pendingCheckInterval;

    public SubscriptionService(IBillingProvider billingProvider, IAppLogger<SubscriptionService> logger)
        : this(billingProvider, logger, TimeSpan.FromSeconds(1))
    {
    }

    public SubscriptionService(IBillingProvider billingProvider, IAppLogger<SubscriptionService> logger, TimeSpan pendingCheckInterval)
    {
        _billingProvider = billingProvider;
        _logger = logger;
        _pendingCheckInterval = pendingCheckInterval;
    }

    public Task<IReadOnlyList<BillingPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        return _billingProvider.ListPlansAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        Guard.Against.Null(subscriber, nameof(subscriber));

        var customer = await _billingProvider.FindCustomerAsync(subscriber.Reference, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<BillingSubscription>();
        }

        var subscriptions = await _billingProvider.ListSubscriptionsAsync(customer, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default)
    {
        Guard.Against.Null(subscriber, nameof(subscriber));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        var plans = await _billingProvider.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => IsSameHandle(p.Handle, planHandle))
            ?? throw new PlanNotFoundException(planHandle);

        var customer = await EnsureCustomerAsync(subscriber, cancellationToken);

        for (var attempt = 1; attempt <= MAX_SIGNUP_ATTEMPTS; attempt++)
        {
            var subscriptions = await _billingProvider.ListSubscriptionsAsync(customer, cancellationToken);
            var ongoing = subscriptions.FirstOrDefault(s => IsSameHandle(s.PlanHandle, plan.Handle) && !s.HasEnded);
            var reference = ongoing?.Reference;

            if (ongoing is null)
            {
                // Checked here, not earlier, so that repeating a request for a plan the shopper already has succeeds.
                if (plan.RequiresPaymentMethod)
                {
                    throw new PaymentMethodRequiredException(plan.Handle);
                }

                reference = NextSubscriptionReference(customer, plan, subscriptions);
                var created = await _billingProvider.TryCreateSubscriptionAsync(customer, plan, reference, cancellationToken);
                if (created is not null)
                {
                    _logger.LogInformation("Created subscription {SubscriptionId} to plan {PlanHandle} for customer {CustomerReference}",
                        created.Id, plan.Handle, customer.Reference);
                    return new SubscribeResult(created, Created: true);
                }
            }

            // Either the shopper is already subscribed or a simultaneous request got there first.
            var existing = await WaitUntilSettledAsync(ongoing, reference, cancellationToken);
            if (existing is { HasEnded: false })
            {
                _logger.LogInformation("Customer {CustomerReference} is already subscribed to plan {PlanHandle} with subscription {SubscriptionId}",
                    customer.Reference, plan.Handle, existing.Id);
                return new SubscribeResult(existing, Created: false);
            }
        }

        throw new BillingProviderException(
            $"Subscribing customer '{customer.Reference}' to plan '{plan.Handle}' kept conflicting with other requests", isUnavailable: true);
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        return await _billingProvider.FindCustomerAsync(subscriber.Reference, cancellationToken)
            ?? await _billingProvider.TryCreateCustomerAsync(subscriber, cancellationToken)
            // A simultaneous request created the customer in between.
            ?? await _billingProvider.FindCustomerAsync(subscriber.Reference, cancellationToken)
            ?? throw new BillingProviderException($"Customer '{subscriber.Reference}' is neither available nor accepted", isUnavailable: false);
    }

    /// <summary>
    /// A signup in progress is visible in a transient state, so give it a moment to reach its real one.
    /// </summary>
    private async Task<BillingSubscription?> WaitUntilSettledAsync(BillingSubscription? subscription, string? reference, CancellationToken cancellationToken)
    {
        if (reference is null || subscription is { IsPending: false })
        {
            return subscription;
        }

        for (var check = 0; check < MAX_PENDING_CHECKS; check++)
        {
            subscription = await _billingProvider.FindSubscriptionAsync(reference, cancellationToken);
            if (subscription is not { IsPending: true })
            {
                break;
            }
            await Task.Delay(_pendingCheckInterval, cancellationToken);
        }

        return subscription;
    }

    /// <summary>
    /// References stay taken after a subscription ends, so each re-subscription gets the next number. Simultaneous
    /// requests see the same history, compute the same reference, and only one of them is accepted.
    /// </summary>
    private static string NextSubscriptionReference(BillingCustomer customer, BillingPlan plan, IEnumerable<BillingSubscription> subscriptions)
    {
        var prefix = $"{customer.Reference}:{plan.Handle}:";
        var last = subscriptions
            .Where(s => s.Reference?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true)
            .Select(s => int.TryParse(s.Reference!.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : 0)
            .DefaultIfEmpty(0)
            .Max();

        return $"{prefix}{last + 1}";
    }

    private static bool IsSameHandle(string? left, string? right) => string.Equals(left, right, StringComparison.Ordinal);
}
