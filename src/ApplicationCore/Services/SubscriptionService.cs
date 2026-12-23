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
/// Orchestrates the subscribe flow against the billing system of record.
/// </summary>
/// <remarks>
/// No subscription state is persisted locally — the billing system is the source of truth, so the
/// flow behaves the same after a restart or on another instance. Idempotency rests on three layers:
/// <list type="number">
/// <item>a per-buyer in-process lock, so a double-click is handled one request at a time;</item>
/// <item>check-then-create against the billing system: an existing live subscription to the plan
/// is returned instead of creating another;</item>
/// <item>deterministic references. The customer reference is the buyer id and the subscription
/// reference is derived from customer, plan and the buyer's history with that plan. The billing
/// system enforces uniqueness of both, so even concurrent requests on different instances cannot
/// create duplicates — the loser is rejected and adopts the winner's record.</item>
/// </list>
/// </remarks>
public class SubscriptionService : ISubscriptionService
{
    public const string DefaultLastName = "(eShopOnWeb)";

    private readonly ISubscriptionBillingGateway _gateway;
    private readonly KeyedAsyncLock _buyerLocks;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(ISubscriptionBillingGateway gateway,
        KeyedAsyncLock buyerLocks,
        IAppLogger<SubscriptionService> logger)
    {
        _gateway = gateway;
        _buyerLocks = buyerLocks;
        _logger = logger;
    }

    public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
        => _gateway.ListPlansAsync(cancellationToken);

    public async Task<SubscribeResult> SubscribeAsync(SubscriptionBuyer buyer, string planHandle, CancellationToken cancellationToken = default)
    {
        Guard.Against.Null(buyer, nameof(buyer));
        Guard.Against.NullOrWhiteSpace(buyer.BuyerId, nameof(buyer.BuyerId));
        Guard.Against.NullOrWhiteSpace(buyer.Email, nameof(buyer.Email));
        Guard.Against.NullOrWhiteSpace(planHandle, nameof(planHandle));

        var plan = await _gateway.FindPlanAsync(planHandle.Trim(), cancellationToken)
            ?? throw new SubscriptionPlanNotFoundException(planHandle);

        if (plan.RequiresPaymentMethod)
        {
            // eShopOnWeb does not capture payment details for subscriptions. Enrolling anyway
            // would sidestep a requirement the merchant put on this plan, so refuse instead.
            throw new BillingRequestRejectedException(
                $"Plan '{plan.Handle}' requires a payment method, which eShopOnWeb cannot collect yet.");
        }

        using (await _buyerLocks.AcquireAsync(buyer.BuyerId, cancellationToken))
        {
            var customer = await EnsureCustomerAsync(buyer, cancellationToken);
            var subscriptions = await _gateway.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);

            var existing = FindLiveSubscription(subscriptions, plan.Handle);
            if (existing is not null)
            {
                _logger.LogInformation("Buyer already holds subscription {SubscriptionId} to plan {PlanHandle} ({State}); returning it.",
                    existing.Id, plan.Handle, existing.State);
                return new SubscribeResult(existing, Created: false);
            }

            var reference = BuildSubscriptionReference(customer.Id, plan.Handle, subscriptions);
            try
            {
                var created = await _gateway.CreateSubscriptionAsync(
                    new NewBillingSubscription(customer.Id, plan.Handle, reference), cancellationToken);
                _logger.LogInformation("Created subscription {SubscriptionId} to plan {PlanHandle} for billing customer {CustomerId}.",
                    created.Id, plan.Handle, customer.Id);
                return new SubscribeResult(created, Created: true);
            }
            catch (BillingRequestRejectedException)
            {
                // A rejection may mean another request (e.g. on another instance) created the
                // subscription first and now owns the reference. Adopt it if so; otherwise the
                // rejection is genuine and propagates.
                var winner = await _gateway.FindSubscriptionByReferenceAsync(reference, cancellationToken);
                if (winner is not null && winner.CustomerId == customer.Id && !winner.HasEnded)
                {
                    _logger.LogInformation("Subscription {SubscriptionId} was created concurrently for plan {PlanHandle}; returning it.",
                        winner.Id, plan.Handle);
                    return new SubscribeResult(winner, Created: false);
                }
                throw;
            }
        }
    }

    public async Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(string buyerId, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(buyerId, nameof(buyerId));

        var customer = await _gateway.FindCustomerByReferenceAsync(buyerId, cancellationToken);
        if (customer is null)
        {
            return Array.Empty<BillingSubscription>();
        }

        var subscriptions = await _gateway.ListCustomerSubscriptionsAsync(customer.Id, cancellationToken);
        return subscriptions
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(s => s.Id)
            .ToList();
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(SubscriptionBuyer buyer, CancellationToken cancellationToken)
    {
        var customer = await _gateway.FindCustomerByReferenceAsync(buyer.BuyerId, cancellationToken);
        if (customer is not null)
        {
            return customer;
        }

        var newCustomer = new NewBillingCustomer(
            Reference: buyer.BuyerId,
            Email: buyer.Email,
            FirstName: FirstNonBlank(buyer.FirstName, LocalPart(buyer.Email), buyer.BuyerId),
            LastName: FirstNonBlank(buyer.LastName, DefaultLastName));
        try
        {
            customer = await _gateway.CreateCustomerAsync(newCustomer, cancellationToken);
            _logger.LogInformation("Created billing customer {CustomerId}.", customer.Id);
            return customer;
        }
        catch (BillingRequestRejectedException)
        {
            // The reference is unique in the billing system: if a concurrent request created the
            // customer first, ours is rejected and theirs is the one to use.
            customer = await _gateway.FindCustomerByReferenceAsync(buyer.BuyerId, cancellationToken);
            if (customer is not null)
            {
                return customer;
            }
            throw;
        }
    }

    private static BillingSubscription? FindLiveSubscription(IEnumerable<BillingSubscription> subscriptions, string planHandle)
        => subscriptions
            .Where(s => IsForPlan(s, planHandle) && !s.HasEnded)
            .OrderByDescending(s => s.CreatedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(s => s.Id)
            .FirstOrDefault();

    /// <summary>
    /// Builds the idempotency key for "this customer's next subscription to this plan". Requests
    /// that observe the same history produce the same reference (and the billing system accepts
    /// only one of them); once a subscription ends, the next signup gets a fresh reference.
    /// </summary>
    public static string BuildSubscriptionReference(long customerId, string planHandle, IEnumerable<BillingSubscription> subscriptions)
    {
        var lastEndedId = subscriptions
            .Where(s => IsForPlan(s, planHandle) && s.HasEnded)
            .Select(s => s.Id)
            .DefaultIfEmpty(0)
            .Max();

        return $"eshop:{customerId}:{planHandle}:{lastEndedId}";
    }

    private static bool IsForPlan(BillingSubscription subscription, string planHandle)
        => string.Equals(subscription.PlanHandle, planHandle, StringComparison.OrdinalIgnoreCase);

    private static string LocalPart(string email)
    {
        var at = email.IndexOf('@');
        return at > 0 ? email[..at] : email;
    }

    private static string FirstNonBlank(params string?[] candidates)
        => candidates.First(c => !string.IsNullOrWhiteSpace(c))!.Trim();
}
