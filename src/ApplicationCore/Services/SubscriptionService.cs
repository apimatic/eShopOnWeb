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
/// Subscription use cases. No subscription data is stored locally: the billing system is the
/// system of record, and shoppers are correlated to it through references derived from their
/// user name. That survives restarts and database re-creation.
/// </summary>
/// <remarks>
/// Duplicate enrolment is prevented at two levels. Requests for one shopper are serialised in
/// this process, and across processes the billing system's unique-reference rule rejects a
/// second customer or subscription carrying the same reference.
/// </remarks>
public class SubscriptionService : ISubscriptionService
{
    private const string ReferencePrefix = "eshop";
    private const int MaxReferenceAttempts = 5;

    private readonly IBillingGateway _billing;
    private readonly KeyedLock _locks;

    public SubscriptionService(IBillingGateway billing, KeyedLock locks)
    {
        _billing = billing;
        _locks = locks;
    }

    public static string CustomerReference(Shopper shopper) =>
        $"{ReferencePrefix}:{shopper.UserName.Trim().ToLowerInvariant()}";

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
        _billing.ListPlansAsync(cancellationToken);

    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(Shopper shopper, CancellationToken cancellationToken = default)
    {
        var customer = await _billing.FindCustomerAsync(CustomerReference(shopper), cancellationToken);
        if (customer is null)
        {
            return Array.Empty<Subscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions.OrderByDescending(s => s.CreatedAt).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Shopper shopper, string planHandle, CancellationToken cancellationToken = default)
    {
        var plans = await _billing.ListPlansAsync(cancellationToken);
        var plan = plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase))
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        var customerReference = CustomerReference(shopper);
        using var _ = await _locks.AcquireAsync(customerReference, cancellationToken);

        var customer = await EnsureCustomerAsync(shopper, customerReference, cancellationToken);

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        var forPlan = subscriptions.Where(s => string.Equals(s.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase)).ToList();
        var live = forPlan.FirstOrDefault(s => !s.IsEnded);
        if (live is not null)
        {
            return new SubscribeResult(live, Created: false);
        }

        // Invoice billing would let Maxio accept this signup anyway, quietly bypassing the merchant's setting.
        if (plan.RequiresPaymentMethod)
        {
            throw new BillingException(BillingFailure.Rejected,
                $"Plan '{plan.Handle}' requires a payment method, which cannot be collected here.");
        }

        return await EnrolAsync(customer, plan, previousEnrolments: forPlan.Count);
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Shopper shopper, string reference, CancellationToken cancellationToken)
    {
        var customer = await _billing.FindCustomerAsync(reference, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        var (firstName, lastName) = NameFrom(shopper);
        try
        {
            // Writes are not tied to the request: abandoning one half-way leaves its outcome unknown.
            return await _billing.CreateCustomerAsync(
                new NewBillingCustomer(reference, firstName, lastName, shopper.Email), CancellationToken.None);
        }
        catch (BillingException ex) when (ex.Failure is BillingFailure.Rejected or BillingFailure.Unavailable)
        {
            // Another instance may have created it first, or ours succeeded and the reply was lost.
            var existing = await _billing.FindCustomerAsync(reference, CancellationToken.None);
            if (existing is not null)
            {
                return existing;
            }
            throw;
        }
    }

    private async Task<SubscribeResult> EnrolAsync(BillingCustomer customer, SubscriptionPlan plan, int previousEnrolments)
    {
        // The billing system never frees a reference, even after cancellation, so number each enrolment.
        for (var attempt = 1; ; attempt++)
        {
            var reference = $"{ReferencePrefix}:{customer.Id}:{plan.Handle}:{previousEnrolments + attempt}";
            try
            {
                var created = await _billing.CreateSubscriptionAsync(
                    new NewSubscription(customer.Id, plan.Handle, reference), CancellationToken.None);
                return new SubscribeResult(created, Created: true);
            }
            catch (BillingException ex) when (ex.Failure is BillingFailure.Rejected or BillingFailure.Unavailable)
            {
                var existing = await _billing.FindSubscriptionAsync(reference, CancellationToken.None);
                if (existing is null)
                {
                    throw;
                }
                if (!existing.IsEnded)
                {
                    // Rejected: someone else enrolled first. Unavailable: our request did go through.
                    return new SubscribeResult(existing, Created: ex.Failure == BillingFailure.Unavailable);
                }
                if (attempt == MaxReferenceAttempts)
                {
                    throw;
                }
            }
        }
    }

    // The store only holds a user name and e-mail, while the billing system requires both name parts.
    private static (string FirstName, string LastName) NameFrom(Shopper shopper)
    {
        var localPart = shopper.Email.Split('@')[0];
        var parts = localPart.Split(new[] { '.', '_', '-', '+' }, 2, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 2
            ? (parts[0], parts[1])
            : (localPart.Length > 0 ? localPart : shopper.UserName, "Shopper");
    }
}
