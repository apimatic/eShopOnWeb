using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

public class SubscriptionService : ISubscriptionService
{
    private const int SettleReReads = 3;

    private readonly IBillingGateway _billing;
    private readonly SubscriberLock _lock;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billing, SubscriberLock subscriberLock,
        IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _lock = subscriberLock;
        _logger = logger;
    }

    public TimeSpan SettleDelay { get; init; } = TimeSpan.FromSeconds(1);

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken)
    {
        var plans = await _billing.ListPlansAsync(cancellationToken);
        return plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Handle, StringComparer.Ordinal).ToList();
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber,
        CancellationToken cancellationToken)
    {
        // Reading never creates a billing customer.
        var customer = await _billing.FindCustomerByReferenceAsync(subscriber.Reference, cancellationToken);
        if (customer is null) return Array.Empty<CustomerSubscription>();

        var subscriptions = await _billing.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken)
    {
        // Only plans of the configured catalog can be subscribed to.
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);
        if (plan.RequiresPaymentMethod) throw new PaymentMethodRequiredException(plan.Handle);

        using var _ = await _lock.AcquireAsync(subscriber.Reference, cancellationToken);

        var customer = await EnsureCustomerAsync(subscriber, cancellationToken);
        var subscriptions = await _billing.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var existing = FindLive(subscriptions, plan.Handle);
        if (existing is not null) return await AlreadySubscribedAsync(existing);

        var request = new NewSubscription(customer.Id, plan.Handle,
            NextReference(subscriber.Reference, plan.Handle, subscriptions));
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            // Once sent, a signup is not abandoned just because the caller went away.
            var created = await _billing.CreateSubscriptionAsync(request, CancellationToken.None);
            _logger.LogInformation("Created subscription {SubscriptionId} to {Plan} for billing customer {CustomerId}.",
                created.Id, plan.Handle, customer.Id);
            return new SubscribeResult(created, Created: true);
        }
        catch (BillingRequestRejectedException)
        {
            // The reference is unique, so another instance may have just completed this same signup.
            var winner = FindLive(
                    await _billing.ListCustomerSubscriptionsAsync(customer.Id, CancellationToken.None), plan.Handle)
                ?? await FindOwnLiveAsync(request);
            if (winner is null) throw;
            return await AlreadySubscribedAsync(winner);
        }
        catch (BillingUnavailableException ex)
        {
            // The outcome is unknown (e.g. timeout after the request was received): read it back.
            _logger.LogWarning("Signup of billing customer {CustomerId} to {Plan} did not complete: {Reason}",
                customer.Id, plan.Handle, ex.Message);
            CustomerSubscription? landed = null;
            try
            {
                landed = await FindOwnLiveAsync(request);
            }
            catch (BillingException)
            {
                // Still unreachable; report the original failure. A retry is safe.
            }

            if (landed is null) throw;
            return new SubscribeResult(landed, Created: true);
        }
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var customer = await _billing.FindCustomerByReferenceAsync(subscriber.Reference, cancellationToken);
        if (customer is not null) return customer;

        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return await _billing.CreateCustomerAsync(subscriber, CancellationToken.None);
        }
        catch (BillingException ex) when (ex is BillingRequestRejectedException or BillingUnavailableException)
        {
            // Either someone else created this reference first, or our create landed without an answer.
            var found = await _billing.FindCustomerByReferenceAsync(subscriber.Reference, CancellationToken.None);
            if (found is null) throw;
            return found;
        }
    }

    /// <summary>
    /// A subscription another instance has only just created may still be "pending", or "active"
    /// with no billing date yet. Gives it a moment, so the caller can be told when they will be billed.
    /// </summary>
    private async Task<SubscribeResult> AlreadySubscribedAsync(CustomerSubscription subscription)
    {
        for (var attempt = 0; attempt < SettleReReads && IsSettling(subscription); attempt++)
        {
            await Task.Delay(SettleDelay, CancellationToken.None);
            var current = await _billing.ListCustomerSubscriptionsAsync(subscription.CustomerId, CancellationToken.None);
            subscription = current.FirstOrDefault(s => s.Id == subscription.Id) ?? subscription;
        }

        return new SubscribeResult(subscription, Created: false);
    }

    private static bool IsSettling(CustomerSubscription subscription) =>
        subscription.State == "pending" || (subscription.State == "active" && subscription.NextBillingAt is null);

    private async Task<CustomerSubscription?> FindOwnLiveAsync(NewSubscription request)
    {
        var found = await _billing.FindSubscriptionByReferenceAsync(request.Reference, CancellationToken.None);
        return found is { IsEnded: false } && found.CustomerId == request.CustomerId ? found : null;
    }

    private static CustomerSubscription? FindLive(IEnumerable<CustomerSubscription> subscriptions, string planHandle) =>
        subscriptions.FirstOrDefault(s =>
            !s.IsEnded && string.Equals(s.PlanHandle, planHandle, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Deterministic for a given billing state: concurrent signups compute the same value, and the
    /// billing system accepts only one of them. The counter lets a user resubscribe after cancelling.
    /// </summary>
    private static string NextReference(string subscriberReference, string planHandle,
        IEnumerable<CustomerSubscription> subscriptions)
    {
        var prefix = $"{subscriberReference}:{planHandle}:";
        var last = subscriptions
            .Where(s => s.Reference is not null && s.Reference.StartsWith(prefix, StringComparison.Ordinal))
            .Select(s => int.TryParse(s.Reference!.AsSpan(prefix.Length), NumberStyles.None,
                CultureInfo.InvariantCulture, out var n) ? n : 0)
            .DefaultIfEmpty(0)
            .Max();
        return prefix + (last + 1).ToString(CultureInfo.InvariantCulture);
    }
}
