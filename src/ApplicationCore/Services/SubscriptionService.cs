using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

public class SubscriptionService : ISubscriptionService
{
    // The most a caller waits on the billing system, however many calls a request makes.
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(30);

    // Separate allowance for finding out what happened after a failed write.
    private static readonly TimeSpan ReconciliationBudget = TimeSpan.FromSeconds(10);

    // Longer than a request can run, so a claim only expires when its holder has died.
    private static readonly TimeSpan ClaimLifetime = TimeSpan.FromMinutes(2);

    // How long further attempts are held back after a write whose outcome is unknown.
    private static readonly TimeSpan UnknownOutcomeHold = TimeSpan.FromMinutes(1);

    private readonly IBillingGateway _billing;
    private readonly ISubscriptionClaimStore _claims;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway billing,
        ISubscriptionClaimStore claims,
        IAppLogger<SubscriptionService> logger)
    {
        _billing = billing;
        _claims = claims;
        _logger = logger;
    }

    public Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken) =>
        WithinBudgetAsync(token => _billing.ListPlansAsync(token), cancellationToken);

    public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber,
        CancellationToken cancellationToken) =>
        WithinBudgetAsync(async token =>
        {
            // Reading never creates a customer.
            var customer = await _billing.FindCustomerAsync(subscriber.Reference, token);
            if (customer is null)
            {
                return (IReadOnlyList<CustomerSubscription>)Array.Empty<CustomerSubscription>();
            }

            var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, token);
            return subscriptions.OrderByDescending(s => s.CreatedAt).ToList();
        }, cancellationToken);

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string productHandle,
        CancellationToken cancellationToken)
    {
        var startedAt = DateTimeOffset.UtcNow;

        // Only plans this shop lists may be subscribed to; checked before anything is written.
        var plans = await ListPlansAsync(cancellationToken);
        var plan = plans.Plans.FirstOrDefault(p => string.Equals(p.Handle, productHandle, StringComparison.OrdinalIgnoreCase));
        if (plan is null)
        {
            throw plans.IsTruncated
                ? new BillingException(BillingFailure.Unavailable, "The plan could not be verified against the plan list.")
                : new BillingException(BillingFailure.UnknownPlan,
                    $"'{productHandle}' is not an available subscription plan. See GET /api/subscription-plans.");
        }

        var claim = await _claims.TryAcquireAsync(subscriber.Reference, ClaimLifetime, cancellationToken);
        if (claim is null)
        {
            return await ResolveConcurrentRequestAsync(subscriber, plan.Handle, cancellationToken);
        }

        var holdClaim = false;
        try
        {
            // From here a write may reach the billing system, so a caller hanging up must not abandon
            // it half way: these calls are bounded by the request budget only.
            var remaining = RequestBudget - (DateTimeOffset.UtcNow - startedAt);
            return await WithinBudgetAsync(async token =>
            {
                var customer = await EnsureCustomerAsync(subscriber, token);

                var existing = await FindLiveSubscriptionAsync(customer.Id, plan.Handle, token);
                if (existing is not null)
                {
                    return new SubscribeResult(existing, AlreadySubscribed: true);
                }

                var created = await CreateSubscriptionAsync(customer.Id, plan.Handle, token);
                _logger.LogInformation("Subscription {SubscriptionId} created for billing customer {CustomerId} on plan {Plan}.",
                    created.Id, customer.Id, plan.Handle);
                return new SubscribeResult(created, AlreadySubscribed: false);
            }, CancellationToken.None, remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
        }
        catch (BillingException ex) when (ex.Failure == BillingFailure.OutcomeUnknown)
        {
            holdClaim = true;
            throw;
        }
        finally
        {
            await SettleClaimAsync(claim, holdClaim);
        }
    }

    private async Task<SubscribeResult> ResolveConcurrentRequestAsync(Subscriber subscriber, string productHandle,
        CancellationToken cancellationToken)
    {
        var subscriptions = await ListSubscriptionsAsync(subscriber, cancellationToken);
        var existing = subscriptions.FirstOrDefault(s => IsLiveOn(s, productHandle));
        if (existing is not null)
        {
            return new SubscribeResult(existing, AlreadySubscribed: true);
        }

        throw new DuplicateException("A subscription request for this account is already being processed. " +
            "Check your subscriptions in a moment before trying again.");
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var existing = await _billing.FindCustomerAsync(subscriber.Reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            return await _billing.CreateCustomerAsync(subscriber, cancellationToken);
        }
        catch (BillingException ex) when (ex.Failure is BillingFailure.OutcomeUnknown or BillingFailure.Rejected)
        {
            // Either the create landed without us hearing about it, or the reference is already taken.
            var found = await TryReconcileAsync(token => _billing.FindCustomerAsync(subscriber.Reference, token));
            if (found is null)
            {
                throw;
            }

            return found;
        }
    }

    private async Task<CustomerSubscription> CreateSubscriptionAsync(int customerId, string productHandle,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _billing.CreateSubscriptionAsync(customerId, productHandle, cancellationToken);
        }
        catch (BillingException ex) when (ex.Failure == BillingFailure.OutcomeUnknown)
        {
            var found = await TryReconcileAsync(token => FindLiveSubscriptionAsync(customerId, productHandle, token));
            if (found is null)
            {
                _logger.LogWarning("Outcome of creating a subscription for billing customer {CustomerId} on plan {Plan} is unknown.",
                    customerId, productHandle);
                throw;
            }

            _logger.LogInformation("Subscription {SubscriptionId} confirmed by re-reading after a failed create.", found.Id);
            return found;
        }
    }

    private async Task<CustomerSubscription?> FindLiveSubscriptionAsync(int customerId, string productHandle,
        CancellationToken cancellationToken)
    {
        var subscriptions = await _billing.ListSubscriptionsAsync(customerId, cancellationToken);
        return subscriptions.FirstOrDefault(s => IsLiveOn(s, productHandle));
    }

    private static bool IsLiveOn(CustomerSubscription subscription, string productHandle) =>
        subscription.IsLive && string.Equals(subscription.ProductHandle, productHandle, StringComparison.OrdinalIgnoreCase);

    private async Task<T?> TryReconcileAsync<T>(Func<CancellationToken, Task<T?>> read) where T : class
    {
        try
        {
            return await WithinBudgetAsync(read, CancellationToken.None, ReconciliationBudget);
        }
        catch (BillingException ex)
        {
            _logger.LogWarning("Re-reading the billing system after a failed write also failed: {Failure}.", ex.Failure);
            return null;
        }
    }

    private async Task SettleClaimAsync(SubscriptionClaim claim, bool hold)
    {
        try
        {
            if (hold)
            {
                await _claims.HoldAsync(claim, UnknownOutcomeHold, CancellationToken.None);
            }
            else
            {
                await _claims.ReleaseAsync(claim, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            // The claim expires by itself; the outcome of the subscribe must still reach the caller.
            _logger.LogWarning("Could not settle a subscription claim: {Error}", ex.GetType().Name);
        }
    }

    private static async Task<T> WithinBudgetAsync<T>(Func<CancellationToken, Task<T>> call,
        CancellationToken cancellationToken, TimeSpan? budget = null)
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        source.CancelAfter(budget ?? RequestBudget);
        try
        {
            return await call(source.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Unavailable,
                "The billing system did not respond in time.", innerException: ex);
        }
    }
}
