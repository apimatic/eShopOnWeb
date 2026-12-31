using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Subscription use cases. The billing provider is the system of record; the local claims only stop the
/// same write being made twice, and every write follows claim, then provider call, then record.
/// </summary>
public class SubscriptionService : ISubscriptionService
{
    /// <summary>Ceiling for all provider calls made on behalf of one request.</summary>
    public static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(30);

    /// <summary>Time allowed for looking up what became of a write that failed.</summary>
    public static readonly TimeSpan ReconciliationBudget = TimeSpan.FromSeconds(10);

    /// <summary>Age after which an unfinished claim is considered abandoned. Longer than any request.</summary>
    public static readonly TimeSpan StaleClaimAfter = TimeSpan.FromMinutes(2);

    private readonly IBillingGateway _billing;
    private readonly ISubscriptionClaimStore _claims;
    private readonly SubscriptionLocks _locks;
    private readonly TimeProvider _clock;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billing,
        ISubscriptionClaimStore claims,
        SubscriptionLocks locks,
        TimeProvider clock,
        IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _claims = claims;
        _locks = locks;
        _clock = clock;
        _logger = logger;
    }

    public Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken = default) =>
        WithinBudgetAsync(token => _billing.ListPlansAsync(token), cancellationToken);

    public Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(BillingUser user,
        CancellationToken cancellationToken = default) =>
        WithinBudgetAsync<IReadOnlyList<BillingSubscription>>(async token =>
        {
            var customerId = await _billing.FindCustomerIdAsync(user.CustomerReference, token);
            if (customerId is null)
            {
                return Array.Empty<BillingSubscription>();
            }

            var subscriptions = await _billing.ListSubscriptionsAsync(customerId.Value, token);
            return subscriptions.OrderByDescending(s => s.CreatedAt).ToList();
        }, cancellationToken);

    public Task<SubscribeResult> SubscribeAsync(BillingUser user, string planHandle,
        CancellationToken cancellationToken = default) =>
        WithinBudgetAsync(async token =>
        {
            // Validate against what the provider offers before writing anything.
            var plan = await ResolvePlanAsync(planHandle, token);

            using var _ = await _locks.AcquireAsync(user.CustomerReference, token);
            var customerId = await EnsureCustomerAsync(user, token);
            return await SubscribeOnceAsync(customerId, user.CustomerReference, plan, token);
        }, cancellationToken);

    private async Task<BillingPlan> ResolvePlanAsync(string planHandle, CancellationToken cancellationToken)
    {
        var catalog = await _billing.ListPlansAsync(cancellationToken);
        var plan = catalog.Plans.FirstOrDefault(p =>
            string.Equals(p.Handle, planHandle, StringComparison.OrdinalIgnoreCase));

        if (plan is not null)
        {
            return plan;
        }

        // With a partial list we cannot tell the caller that the plan does not exist.
        if (catalog.IsTruncated)
        {
            throw new BillingUnavailableException();
        }

        throw new PlanNotFoundException(planHandle);
    }

    private async Task<int> EnsureCustomerAsync(BillingUser user, CancellationToken cancellationToken)
    {
        var reference = user.CustomerReference;
        var existing = await _billing.FindCustomerIdAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing.Value;
        }

        var claim = new BillingCustomerClaim(reference, _clock.GetUtcNow());
        if (!await _claims.TryAddAsync(claim, cancellationToken))
        {
            existing = await _billing.FindCustomerIdAsync(reference, cancellationToken);
            if (existing is not null)
            {
                return existing.Value;
            }

            var held = await _claims.FindCustomerClaimAsync(reference, cancellationToken);
            if (held is not null)
            {
                // A finished claim without a customer at the provider means the customer was removed there.
                if (held.BillingCustomerId is null && !IsStale(held.ClaimedAt))
                {
                    throw new SubscriptionInProgressException();
                }

                await _claims.ReleaseAsync(held);
            }

            if (!await _claims.TryAddAsync(claim, cancellationToken))
            {
                throw new SubscriptionInProgressException();
            }
        }

        int customerId;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            customerId = await _billing.CreateCustomerAsync(user.ToNewCustomer());
        }
        catch (BillingRejectedException)
        {
            // The reference is unique at the provider: a refusal can mean the customer already exists.
            var found = await TryFindCustomerAsync(reference);
            if (found is null)
            {
                await _claims.ReleaseAsync(claim);
                throw;
            }

            customerId = found.Value;
        }
        catch (BillingOutcomeUnknownException)
        {
            var found = await TryFindCustomerAsync(reference);
            if (found is null)
            {
                // The claim stays until it goes stale; the next attempt looks the customer up first.
                _logger.LogWarning("Outcome of creating a billing customer is unknown (claim {ClaimToken}).", claim.Token);
                throw;
            }

            customerId = found.Value;
        }
        catch (Exception ex) when (ex is BillingUnavailableException or OperationCanceledException)
        {
            // Nothing was created.
            await _claims.ReleaseAsync(claim);
            throw;
        }

        claim.Complete(customerId);
        await TryRecordAsync(() => _claims.UpdateAsync(claim));
        _logger.LogInformation("Billing customer {CustomerId} is ready.", customerId);
        return customerId;
    }

    private async Task<SubscribeResult> SubscribeOnceAsync(int customerId, string customerReference,
        BillingPlan plan, CancellationToken cancellationToken)
    {
        // The second pass runs only after releasing a claim that no longer stands for anything.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var claim = new SubscriptionClaim(customerReference, plan.Handle, _clock.GetUtcNow());
            if (await _claims.TryAddAsync(claim, cancellationToken))
            {
                return await CreateOrAdoptAsync(customerId, plan, claim, cancellationToken);
            }

            var held = await _claims.FindSubscriptionClaimAsync(customerReference, plan.Handle, cancellationToken);
            if (held is null)
            {
                continue;
            }

            var current = await FindForClaimAsync(customerId, held, cancellationToken);
            if (current is { IsLive: true })
            {
                held.Complete(current.Id);
                await TryRecordAsync(() => _claims.UpdateAsync(held));
                return new SubscribeResult(current, Created: false);
            }

            if (current is null && held.Status != SubscriptionClaimStatus.Completed && !IsStale(held.ClaimedAt))
            {
                if (held.Status == SubscriptionClaimStatus.Unknown)
                {
                    throw new BillingOutcomeUnknownException();
                }

                throw new SubscriptionInProgressException();
            }

            // The subscription ended, or the attempt that held the claim never created one.
            await _claims.ReleaseAsync(held);
        }

        throw new SubscriptionInProgressException();
    }

    private async Task<BillingSubscription?> FindForClaimAsync(int customerId, SubscriptionClaim claim,
        CancellationToken cancellationToken)
    {
        var subscriptions = await _billing.ListSubscriptionsAsync(customerId, cancellationToken);
        return subscriptions.FirstOrDefault(s => s.IsLiveFor(claim.PlanHandle))
            ?? await _billing.FindSubscriptionAsync(claim.SubscriptionReference, cancellationToken);
    }

    private async Task<SubscribeResult> CreateOrAdoptAsync(int customerId, BillingPlan plan,
        SubscriptionClaim claim, CancellationToken cancellationToken)
    {
        BillingSubscription subscription;
        var created = true;
        try
        {
            // Claims are local and can be lost (in-memory database, another deployment), so ask the
            // provider whether the shopper already holds this plan.
            var existing = (await _billing.ListSubscriptionsAsync(customerId, cancellationToken))
                .FirstOrDefault(s => s.IsLiveFor(claim.PlanHandle));

            if (existing is not null)
            {
                subscription = existing;
                created = false;
            }
            else
            {
                cancellationToken.ThrowIfCancellationRequested();
                subscription = await _billing.CreateSubscriptionAsync(customerId, plan,
                    claim.SubscriptionReference);
            }
        }
        catch (BillingOutcomeUnknownException)
        {
            var found = await TryFindSubscriptionAsync(customerId, claim);
            if (found is null)
            {
                claim.MarkUnknown();
                await TryRecordAsync(() => _claims.UpdateAsync(claim));
                _logger.LogWarning("Outcome of creating subscription {SubscriptionReference} is unknown.",
                    claim.SubscriptionReference);
                throw;
            }

            subscription = found;
        }
        catch (Exception ex) when (ex is BillingRejectedException or BillingUnavailableException or OperationCanceledException)
        {
            // Nothing was created.
            await _claims.ReleaseAsync(claim);
            throw;
        }

        claim.Complete(subscription.Id);
        await TryRecordAsync(() => _claims.UpdateAsync(claim));
        _logger.LogInformation("Subscription {SubscriptionId} is {State} (created: {Created}).",
            subscription.Id, subscription.State ?? "unknown", created);
        return new SubscribeResult(subscription, created);
    }

    private async Task<int?> TryFindCustomerAsync(string reference)
    {
        using var timeout = new CancellationTokenSource(ReconciliationBudget);
        try
        {
            return await _billing.FindCustomerIdAsync(reference, timeout.Token);
        }
        catch (Exception ex) when (ex is BillingUnavailableException or OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<BillingSubscription?> TryFindSubscriptionAsync(int customerId, SubscriptionClaim claim)
    {
        using var timeout = new CancellationTokenSource(ReconciliationBudget);
        try
        {
            return await _billing.FindSubscriptionAsync(claim.SubscriptionReference, timeout.Token)
                ?? (await _billing.ListSubscriptionsAsync(customerId, timeout.Token))
                    .FirstOrDefault(s => s.IsLiveFor(claim.PlanHandle));
        }
        catch (Exception ex) when (ex is BillingUnavailableException or OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// A claim that cannot be updated must not fail a request the provider has already honoured; the next
    /// request settles it against the provider.
    /// </summary>
    private async Task TryRecordAsync(Func<Task> record)
    {
        try
        {
            await record();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Could not record a billing claim: {Error}", ex.GetType().Name);
        }
    }

    private bool IsStale(DateTimeOffset claimedAt) => _clock.GetUtcNow() - claimedAt >= StaleClaimAfter;

    private static async Task<T> WithinBudgetAsync<T>(Func<CancellationToken, Task<T>> work,
        CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(RequestBudget);
        try
        {
            return await work(budget.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingUnavailableException(ex);
        }
    }
}
