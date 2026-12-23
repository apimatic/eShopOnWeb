using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Subscription use cases.
///
/// No local mapping between users and billing records is stored. Both are addressed by references derived
/// from the user name, and the billing system enforces that a reference is used only once. That keeps repeated
/// and concurrent requests safe across restarts and across multiple API instances.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    private const string ReferencePrefix = "eshop";
    private const int MaxReferenceAttempts = 5;

    // Serialises subscribe requests for one user within this process, so a double-click is resolved
    // without provoking a rejection from the billing system. Correctness does not depend on it.
    private static readonly SemaphoreSlim[] UserLocks =
        Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly ISubscriptionBillingGateway _billing;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(ISubscriptionBillingGateway billing, IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _logger = logger;
    }

    public static string CustomerReferenceFor(string userName) =>
        $"{ReferencePrefix}:{userName.Trim().ToLowerInvariant()}";

    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var plans = await _billing.ListPlansAsync(cancellationToken);
        return plans.OrderBy(p => p.PriceInCents).ThenBy(p => p.Handle, StringComparer.Ordinal).ToList();
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber,
        CancellationToken cancellationToken = default)
    {
        // Reading must not create billing records: a user who never subscribed simply has none.
        var customer = await _billing.FindCustomerAsync(CustomerReferenceFor(subscriber.UserName), cancellationToken);
        if (customer is null) return Array.Empty<CustomerSubscription>();

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken = default)
    {
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new BillingException(BillingErrorKind.PlanNotFound, "The requested subscription plan does not exist.");

        var customerReference = CustomerReferenceFor(subscriber.UserName);
        var userLock = UserLocks[(uint)customerReference.GetHashCode() % UserLocks.Length];

        await userLock.WaitAsync(cancellationToken);
        try
        {
            return await SubscribeLockedAsync(subscriber, customerReference, plan, cancellationToken);
        }
        finally
        {
            userLock.Release();
        }
    }

    private async Task<SubscribeResult> SubscribeLockedAsync(Subscriber subscriber, string customerReference,
        SubscriptionPlan plan, CancellationToken cancellationToken)
    {
        var customer = await _billing.FindCustomerAsync(customerReference, cancellationToken);
        var forPlan = customer is null
            ? new List<CustomerSubscription>()
            : (await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken))
                .Where(s => IsForPlan(s, plan))
                .ToList();

        var current = forPlan.Where(s => !s.IsEnded).OrderByDescending(s => s.CreatedAt).FirstOrDefault();
        if (current is not null) return new SubscribeResult(current, Created: false);

        // Checked before creating anything, so a request that cannot succeed leaves no records behind.
        if (plan.RequiresPaymentMethod)
        {
            throw new BillingException(BillingErrorKind.PaymentMethodRequired,
                "This plan requires a payment method, which the store does not collect yet.");
        }

        customer ??= await CreateCustomerAsync(subscriber, customerReference, cancellationToken);

        // A finished subscription keeps its reference for ever, so subscribing again needs the next one.
        for (var sequence = forPlan.Count + 1; sequence <= forPlan.Count + MaxReferenceAttempts; sequence++)
        {
            var reference = sequence == 1
                ? $"{customerReference}:{plan.Handle}"
                : $"{customerReference}:{plan.Handle}:{sequence}";

            var result = await TryCreateSubscriptionAsync(customer, plan, reference);
            if (result is not null) return result;
        }

        throw new BillingException(BillingErrorKind.Conflict,
            "The subscription could not be created because of conflicting billing records.");
    }

    /// <returns>Null when the reference belongs to some other record and the next one should be tried.</returns>
    private async Task<SubscribeResult?> TryCreateSubscriptionAsync(BillingCustomer customer, SubscriptionPlan plan,
        string reference)
    {
        try
        {
            // Writes are not tied to the caller's cancellation token: abandoning one half-way
            // would leave the outcome unknown.
            var created = await _billing.CreateSubscriptionAsync(
                new NewSubscription(customer.Id, plan.Handle, reference), CancellationToken.None);
            return new SubscribeResult(created, Created: true);
        }
        catch (BillingException ex) when (ex.Kind is BillingErrorKind.Rejected or BillingErrorKind.Unavailable)
        {
            // Either another request used this reference first, or the write succeeded and the answer was lost.
            var holder = await _billing.FindSubscriptionAsync(reference, CancellationToken.None);
            if (holder is null) throw;

            if (holder.CustomerId != customer.Id || !IsForPlan(holder, plan) || holder.IsEnded) return null;

            _logger.LogWarning("Recovered existing subscription {SubscriptionId} after a failed create ({Kind}).",
                holder.Id, ex.Kind);
            return new SubscribeResult(holder, Created: ex.Kind == BillingErrorKind.Unavailable);
        }
    }

    private async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, string reference,
        CancellationToken cancellationToken)
    {
        var (firstName, lastName) = DeriveName(subscriber.UserName);
        try
        {
            return await _billing.CreateCustomerAsync(
                new NewBillingCustomer(reference, firstName, lastName, subscriber.Email), CancellationToken.None);
        }
        catch (BillingException ex) when (ex.Kind is BillingErrorKind.Rejected or BillingErrorKind.Unavailable)
        {
            var existing = await _billing.FindCustomerAsync(reference, cancellationToken);
            if (existing is null) throw;
            return existing;
        }
    }

    private static bool IsForPlan(CustomerSubscription subscription, SubscriptionPlan plan) =>
        string.Equals(subscription.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The billing system requires a first and last name, which the store does not record.
    /// </summary>
    private static (string FirstName, string LastName) DeriveName(string userName)
    {
        var localPart = userName.Split('@')[0];
        var words = localPart.Split(new[] { '.', '_', '-', '+', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => char.ToUpperInvariant(w[0]) + w[1..])
            .ToArray();

        return words.Length switch
        {
            0 => ("eShop", "Customer"),
            1 => (words[0], "Customer"),
            _ => (words[0], string.Join(' ', words[1..]))
        };
    }
}
