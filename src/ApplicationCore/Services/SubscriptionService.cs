using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Subscription use cases. The billing system (Maxio Advanced Billing) is the system of record: nothing is
/// stored locally, a shopper is linked to their billing customer through <see cref="BillingCustomerReference"/>.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    /// <summary>Last name sent to the billing system for shoppers that have no name on file (it requires one).</summary>
    public const string PlaceholderLastName = "(eShopOnWeb)";

    // How long to keep looking for a subscription created by a concurrent, identical request.
    private static readonly TimeSpan[] _duplicateReconcileDelays =
    {
        TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)
    };

    // After a call whose outcome is unknown, look right away and once more shortly after.
    private static readonly TimeSpan[] _unknownOutcomeReconcileDelays = { TimeSpan.Zero, TimeSpan.FromSeconds(1) };

    private readonly ISubscriptionBillingGateway _gateway;
    private readonly SubscriptionRequestCoordinator _coordinator;
    private readonly IAppLogger<SubscriptionService> _logger;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public SubscriptionService(ISubscriptionBillingGateway gateway,
        SubscriptionRequestCoordinator coordinator,
        IAppLogger<SubscriptionService> logger)
        : this(gateway, coordinator, logger, Task.Delay)
    {
    }

    public SubscriptionService(ISubscriptionBillingGateway gateway,
        SubscriptionRequestCoordinator coordinator,
        IAppLogger<SubscriptionService> logger,
        Func<TimeSpan, CancellationToken, Task> delay)
    {
        _gateway = gateway;
        _coordinator = coordinator;
        _logger = logger;
        _delay = delay;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var plans = await _gateway.ListPlansAsync(cancellationToken);
        return plans
            .OrderBy(p => p.PriceInCents)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<PlanSubscription>> ListSubscriptionsAsync(string buyerId, CancellationToken cancellationToken = default)
    {
        var customer = await _gateway.FindCustomerByReferenceAsync(BillingCustomerReference.For(buyerId), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<PlanSubscription>();
        }

        var subscriptions = await _gateway.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(s => s.Id)
            .ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default)
    {
        Guard.Against.Null(subscriber, nameof(subscriber));
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new BillingException(BillingErrorKind.InvalidRequest, "A plan handle is required to subscribe.");
        }

        // Only plans of the configured catalog can be bought through this API, whatever else exists on the site.
        var plans = await _gateway.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new BillingException(BillingErrorKind.PlanNotFound, $"Subscription plan '{planHandle.Trim()}' was not found.");

        if (plan.RequiresPaymentMethod)
        {
            throw new BillingException(BillingErrorKind.Rejected,
                $"Subscription plan '{plan.Handle}' requires a payment method at signup, which this API does not collect.");
        }

        var reference = BillingCustomerReference.For(subscriber.BuyerId);

        // Serialize the check-then-create sequence per shopper so a double-click cannot interleave.
        using var _ = await _coordinator.AcquireAsync(reference, cancellationToken);

        var customer = await EnsureCustomerAsync(subscriber, reference, cancellationToken);

        var subscriptions = await _gateway.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var current = FindCurrent(subscriptions, plan);
        if (current is not null)
        {
            _logger.LogInformation("Customer {CustomerId} already has subscription {SubscriptionId} ({State}) to plan {PlanHandle}; nothing created.",
                customer.Id, current.Id, current.State, plan.Handle);
            return new SubscribeResult(current, Created: false);
        }

        // The token is derived from what is being asked for and the customer's subscription history, so
        // identical concurrent requests - even from another process - present the same token and the billing
        // system lets only one of them through. Once the history changes (the subscription exists, or a later
        // cancellation makes room for a new signup) the token changes with it.
        var intentKey = $"{customer.Id}|{plan.Handle}|{subscriptions.Count}|{subscriptions.Select(s => s.Id).DefaultIfEmpty(0).Max()}";
        var uniquenessToken = CreateUniquenessToken(intentKey, _coordinator.GetAttempt(intentKey));

        try
        {
            var created = await _gateway.CreateSubscriptionAsync(customer.Id, plan.Handle, uniquenessToken, cancellationToken);
            _logger.LogInformation("Created subscription {SubscriptionId} ({State}) to plan {PlanHandle} for customer {CustomerId}.",
                created.Id, created.State, plan.Handle, customer.Id);
            return new SubscribeResult(created, Created: true);
        }
        catch (BillingException ex) when (ex.Kind == BillingErrorKind.DuplicateSubmission)
        {
            // An identical submission already reached the billing system. Never retry blindly: find out what it produced.
            var existing = await TryFindCurrentAsync(customer.Id, plan, _duplicateReconcileDelays, cancellationToken);
            if (existing is not null)
            {
                _logger.LogInformation("Subscribe request for customer {CustomerId} and plan {PlanHandle} duplicated a concurrent one; returning subscription {SubscriptionId}.",
                    customer.Id, plan.Handle, existing.Id);
                return new SubscribeResult(existing, Created: false);
            }

            // The earlier submission was refused or is still in flight. Its token is spent either way; use a new one next time.
            _coordinator.MarkTokenSpent(intentKey);
            _logger.LogWarning("Subscribe request for customer {CustomerId} and plan {PlanHandle} was refused as a duplicate submission but no subscription exists yet.",
                customer.Id, plan.Handle);
            throw new BillingException(BillingErrorKind.Conflict,
                "An identical subscription request was submitted moments ago and has not produced a subscription. Please try again shortly.",
                retryAfter: TimeSpan.FromSeconds(5), innerException: ex);
        }
        catch (BillingException ex) when (ex.OutcomeUnknown)
        {
            // The call may have gone through. Report success if it did; otherwise the caller can safely retry:
            // the same token is presented again, so a late-arriving original cannot produce a second subscription.
            var existing = await TryFindCurrentAsync(customer.Id, plan, _unknownOutcomeReconcileDelays, cancellationToken);
            if (existing is not null)
            {
                _logger.LogWarning("Subscribe call for customer {CustomerId} and plan {PlanHandle} failed ({Kind}) but subscription {SubscriptionId} exists; treating as created.",
                    customer.Id, plan.Handle, ex.Kind, existing.Id);
                return new SubscribeResult(existing, Created: true);
            }

            throw;
        }
        catch (BillingException ex) when (ex.Kind == BillingErrorKind.Rejected)
        {
            // A refused submission still consumes its token; do not let that block a corrected retry.
            _coordinator.MarkTokenSpent(intentKey);
            throw;
        }
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber, string reference, CancellationToken cancellationToken)
    {
        var customer = await _gateway.FindCustomerByReferenceAsync(reference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        var (firstName, lastName) = ResolveName(subscriber);
        try
        {
            customer = await _gateway.CreateCustomerAsync(
                new NewBillingCustomer(reference, subscriber.Email, firstName, lastName), cancellationToken);
            _logger.LogInformation("Created billing customer {CustomerId} for reference {Reference}.", customer.Id, reference);
            return customer;
        }
        catch (BillingException ex) when (ex.Kind == BillingErrorKind.Rejected || ex.OutcomeUnknown)
        {
            // The reference is unique in the billing system. A refusal therefore usually means another request
            // created the customer first, and an unknown outcome may mean ours did: look again before giving up.
            BillingCustomer? existing = null;
            try
            {
                existing = await _gateway.FindCustomerByReferenceAsync(reference, cancellationToken);
            }
            catch (BillingException) when (ex.OutcomeUnknown)
            {
                // Still unreachable; report the original failure.
            }

            if (existing is null)
            {
                throw;
            }

            return existing;
        }
    }

    private async Task<PlanSubscription?> TryFindCurrentAsync(long customerId, SubscriptionPlan plan, TimeSpan[] delays, CancellationToken cancellationToken)
    {
        PlanSubscription? current = null;
        foreach (var delay in delays)
        {
            if (delay > TimeSpan.Zero)
            {
                await _delay(delay, cancellationToken);
            }

            try
            {
                current = FindCurrent(await _gateway.ListCustomerSubscriptionsAsync(customerId, cancellationToken), plan) ?? current;
            }
            catch (BillingException ex)
            {
                _logger.LogWarning("Could not re-read subscriptions of customer {CustomerId} while reconciling ({Kind}).", customerId, ex.Kind);
                break;
            }

            // A subscription that is still being created has no billing dates yet; give it a moment to settle
            // so the caller gets the same confirmation the creating request did.
            if (current is not null && !current.IsBeingCreated)
            {
                break;
            }
        }

        return current;
    }

    private static PlanSubscription? FindCurrent(IEnumerable<PlanSubscription> subscriptions, SubscriptionPlan plan) =>
        subscriptions
            .Where(s => !s.IsEnded && s.IsForPlan(plan))
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(s => s.Id)
            .FirstOrDefault();

    private static (string FirstName, string LastName) ResolveName(Subscriber subscriber)
    {
        // eShopOnWeb accounts carry no personal name, but the billing system requires both parts.
        var firstName = subscriber.FirstName?.Trim();
        if (string.IsNullOrEmpty(firstName))
        {
            var at = subscriber.Email.IndexOf('@');
            firstName = at > 0 ? subscriber.Email[..at] : subscriber.BuyerId;
        }

        var lastName = subscriber.LastName?.Trim();
        return (firstName, string.IsNullOrEmpty(lastName) ? PlaceholderLastName : lastName);
    }

    private static string CreateUniquenessToken(string intentKey, int attempt)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"eshopweb-subscription|{intentKey}|{attempt}"));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
