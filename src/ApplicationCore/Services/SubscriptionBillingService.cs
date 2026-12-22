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

/// <summary>
/// Default <see cref="ISubscriptionBillingService"/> implementation.
///
/// Idempotency strategy (no local persistence required — Maxio is the system of record):
///  - The Maxio customer for a user is keyed by a deterministic reference derived from the user's
///    account name; creation is a lookup-or-create with conflict recovery.
///  - Subscriptions carry a deterministic reference per user + plan. Before creating, the user's
///    existing subscriptions are checked for a live subscription on the plan; a lost race is
///    recovered from the "already exists" conflict by reading the subscription back.
/// </summary>
public class SubscriptionBillingService : ISubscriptionBillingService
{
    private const string CustomerReferencePrefix = "eshop-cus";
    private const string SubscriptionReferencePrefix = "eshop-sub";

    // Subscriptions in these states no longer hold the user's enrollment; the user may
    // subscribe to the plan again (a new subscription record is created for them).
    private static readonly HashSet<string> TerminalStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired"
    };

    private readonly IMaxioBillingClient _client;

    public SubscriptionBillingService(IMaxioBillingClient client)
    {
        _client = Guard.Against.Null(client);
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetAvailablePlansAsync(CancellationToken cancellationToken = default)
    {
        return await _client.GetPlansAsync(cancellationToken);
    }

    public async Task<SubscriptionEnrollmentResult> SubscribeAsync(string userName, string planHandle,
        CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        var plans = await _client.GetPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        var customer = await _client.EnsureCustomerAsync(
            CustomerReference(userName),
            EmailFor(userName),
            FirstNameFor(userName),
            LastNameFor(userName),
            cancellationToken);

        var existingSubscriptions = await _client.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        var liveSubscription = existingSubscriptions.FirstOrDefault(s =>
            string.Equals(s.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase) &&
            !TerminalStates.Contains(s.State));

        if (liveSubscription is not null)
        {
            return new SubscriptionEnrollmentResult(liveSubscription, alreadyEnrolled: true);
        }

        var subscriptionReference = SubscriptionReference(userName, plan.Handle);
        try
        {
            var created = await _client.CreateSubscriptionAsync(customer.Id, plan.Handle, subscriptionReference, cancellationToken);
            return new SubscriptionEnrollmentResult(created, alreadyEnrolled: false);
        }
        catch (SubscriptionAlreadyExistsException)
        {
            // A concurrent/duplicate request won the race for this reference — read the
            // existing subscription back so the caller still gets a confirmed enrollment.
            var raced = await _client.FindSubscriptionByReferenceAsync(subscriptionReference, cancellationToken);
            return new SubscriptionEnrollmentResult(raced, alreadyEnrolled: true);
        }
    }

    public async Task<IReadOnlyList<CustomerSubscription>> GetMySubscriptionsAsync(string userName,
        CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));

        var customer = await _client.FindCustomerByReferenceAsync(CustomerReference(userName), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        return await _client.GetCustomerSubscriptionsAsync(customer.Id, cancellationToken);
    }

    // Maxio references are stable strings scoped to the site. Deriving them from the user's
    // account name keeps the mapping durable across app restarts (no local state needed).
    public static string CustomerReference(string userName) =>
        $"{CustomerReferencePrefix}:{userName.Trim().ToLowerInvariant()}";

    public static string SubscriptionReference(string userName, string planHandle) =>
        $"{SubscriptionReferencePrefix}:{userName.Trim().ToLowerInvariant()}:{planHandle.Trim().ToLowerInvariant()}";

    // Maxio requires a non-blank first and last name on customers. eShopOnWeb accounts are
    // identified by account name (an email address in the seeded demo data); derive reasonable
    // display names from it until real profile names are captured at registration.
    public static string EmailFor(string userName)
    {
        var trimmed = userName.Trim();
        return trimmed.Contains('@') ? trimmed : $"{trimmed}@eshop.local";
    }

    public static string FirstNameFor(string userName)
    {
        var trimmed = userName.Trim();
        var at = trimmed.IndexOf('@');
        return at > 0 ? trimmed[..at] : trimmed;
    }

    public static string LastNameFor(string userName) => "eShop";
}