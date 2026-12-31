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
    private const string PendingMessage =
        "A subscription request for this account is still being processed. Check your subscriptions, or try again shortly.";

    /// <summary>Upper bound on the billing calls made for one request.</summary>
    private static readonly TimeSpan OperationBudget = TimeSpan.FromSeconds(30);

    /// <summary>Upper bound on the re-read that settles a write whose result was lost.</summary>
    private static readonly TimeSpan SettlementBudget = TimeSpan.FromSeconds(10);

    /// <summary>How long a duplicate request waits for the one already running (a double-click).</summary>
    private static readonly TimeSpan ClaimWait = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ClaimPollInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>Age after which a claim is abandoned: no request that took it can still be running.</summary>
    public static readonly TimeSpan ClaimExpiry = TimeSpan.FromMinutes(2);

    private readonly IBillingGateway _billing;
    private readonly ISubscriptionClaimStore _claims;
    private readonly IAppLogger<SubscriptionService> _logger;
    private readonly TimeProvider _clock;

    public SubscriptionService(IBillingGateway billing,
        ISubscriptionClaimStore claims,
        IAppLogger<SubscriptionService> logger,
        TimeProvider clock)
    {
        _billing = billing;
        _claims = claims;
        _logger = logger;
        _clock = clock;
    }

    public async Task<PlanCatalog> ListPlansAsync(CancellationToken cancellationToken)
    {
        using var deadline = BoundedBy(cancellationToken);
        return await _billing.ListPlansAsync(deadline.Token);
    }

    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(Subscriber subscriber,
        CancellationToken cancellationToken)
    {
        using var deadline = BoundedBy(cancellationToken);

        var customer = await _billing.FindCustomerAsync(subscriber.CustomerReference, deadline.Token);
        if (customer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, deadline.Token);
        await SettleFromListingAsync(subscriber, subscriptions);

        return subscriptions.OrderByDescending(s => s.Id).ToList();
    }

    public async Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken)
    {
        var plan = await FindOfferedPlanAsync(planHandle, cancellationToken);
        var claim = await AcquireClaimAsync(subscriber, plan.Handle, cancellationToken);

        // From here on we may write to the billing system, so a client that disconnects (a double-click
        // cancels the first request) must not abandon the work halfway.
        using var deadline = new CancellationTokenSource(OperationBudget, _clock);

        SubscribeResult result;
        try
        {
            result = await EnrollAsync(subscriber, plan, claim, deadline.Token);
        }
        catch (BillingOutcomeUnknownException ex)
        {
            claim.MarkOutcomeUnknown(_clock.GetUtcNow());
            await _claims.TryUpdateAsync(claim);
            _logger.LogWarning("Enrollment in plan {PlanHandle} has an unknown outcome; attempt reference {Reference}",
                plan.Handle, claim.SubscriptionReference ?? "(customer not yet created)");
            throw new SubscriptionPendingException(PendingMessage, ex);
        }
        catch
        {
            await _claims.ReleaseAsync(claim);
            throw;
        }

        await _claims.ReleaseAsync(claim);
        _logger.LogInformation("Plan {PlanHandle}: subscription {SubscriptionId} for billing customer {CustomerId} ({Result})",
            plan.Handle, result.Subscription.Id!, result.Subscription.CustomerId!,
            result.Created ? "created" : "already subscribed");

        return result;
    }

    private async Task<SubscriptionPlan> FindOfferedPlanAsync(string planHandle, CancellationToken cancellationToken)
    {
        var catalog = await ListPlansAsync(cancellationToken);
        var plan = catalog.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is not null)
        {
            return plan;
        }

        if (catalog.Truncated)
        {
            throw new BillingUnavailableException("The plan could not be verified against the plan catalog.");
        }

        throw new UnknownPlanException($"'{planHandle}' is not an available subscription plan.");
    }

    private async Task<SubscriptionClaim> AcquireClaimAsync(Subscriber subscriber, string planHandle,
        CancellationToken cancellationToken)
    {
        var reference = subscriber.CustomerReference;
        var giveUpAt = _clock.GetUtcNow() + ClaimWait;

        while (true)
        {
            var claim = new SubscriptionClaim(reference, planHandle, _clock.GetUtcNow());
            if (await _claims.TryAddAsync(claim))
            {
                return claim;
            }

            var holder = await _claims.FindAsync(reference);
            if (holder is not null)
            {
                if (await CanTakeOverAsync(holder))
                {
                    if (await _claims.TryTakeOverAsync(holder, planHandle, _clock.GetUtcNow()))
                    {
                        return holder;
                    }
                }
                else if (holder.Status == SubscriptionClaimStatus.OutcomeUnknown)
                {
                    throw new SubscriptionPendingException(PendingMessage);
                }
            }

            if (_clock.GetUtcNow() >= giveUpAt)
            {
                throw new SubscriptionPendingException(PendingMessage);
            }

            await Task.Delay(ClaimPollInterval, _clock, cancellationToken);
        }
    }

    /// <summary>
    /// A claim can be taken over once it has expired, or once the billing system shows that its
    /// unconfirmed write did happen. Enrollment re-reads the billing system before writing, so taking
    /// over never repeats a write that has landed.
    /// </summary>
    private async Task<bool> CanTakeOverAsync(SubscriptionClaim holder)
    {
        if (_clock.GetUtcNow() - holder.UpdatedAt >= ClaimExpiry)
        {
            return true;
        }

        if (holder.Status != SubscriptionClaimStatus.OutcomeUnknown)
        {
            return false;
        }

        using var deadline = new CancellationTokenSource(SettlementBudget, _clock);
        try
        {
            return holder.SubscriptionReference is null
                ? await _billing.FindCustomerAsync(holder.CustomerReference, deadline.Token) is not null
                : await _billing.FindSubscriptionAsync(holder.SubscriptionReference, deadline.Token) is not null;
        }
        catch (BillingException)
        {
            return false;
        }
    }

    private async Task<SubscribeResult> EnrollAsync(Subscriber subscriber, SubscriptionPlan plan,
        SubscriptionClaim claim, CancellationToken cancellationToken)
    {
        var customer = await _billing.FindCustomerAsync(subscriber.CustomerReference, cancellationToken)
            ?? await CreateCustomerAsync(subscriber, cancellationToken);

        var subscriptions = await _billing.ListSubscriptionsAsync(customer.Id, cancellationToken);
        var existing = subscriptions.FirstOrDefault(s =>
            !s.HasEnded && string.Equals(s.PlanHandle, plan.Handle, StringComparison.Ordinal));
        if (existing is not null)
        {
            return new SubscribeResult(existing, Created: false);
        }

        var reference = $"eshop-sub-{Guid.NewGuid():N}";
        claim.StartSubscriptionAttempt(reference, _clock.GetUtcNow());
        if (!await _claims.TryUpdateAsync(claim))
        {
            throw new SubscriptionPendingException(PendingMessage);
        }

        try
        {
            var created = await _billing.CreateSubscriptionAsync(customer.Id, plan, reference, cancellationToken);
            return new SubscribeResult(created, Created: true);
        }
        catch (BillingOutcomeUnknownException)
        {
            var found = await TryFindAttemptAsync(customer.Id, plan.Handle, reference);
            if (found is null)
            {
                throw;
            }

            return new SubscribeResult(found, Created: true);
        }
    }

    private async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        try
        {
            return await _billing.CreateCustomerAsync(subscriber, cancellationToken);
        }
        catch (BillingException ex) when (ex is BillingRejectedException or BillingOutcomeUnknownException)
        {
            // The reference is unique in the billing system: either another instance created the customer
            // first (we are refused) or our own request landed and the answer was lost.
            using var deadline = new CancellationTokenSource(SettlementBudget, _clock);
            BillingCustomer? existing = null;
            try
            {
                existing = await _billing.FindCustomerAsync(subscriber.CustomerReference, deadline.Token);
            }
            catch (BillingException lookupFailure)
            {
                _logger.LogWarning("Could not re-read the billing customer after a failed create: {Error}",
                    lookupFailure.Message);
            }

            if (existing is null)
            {
                throw;
            }

            return existing;
        }
    }

    private async Task<CustomerSubscription?> TryFindAttemptAsync(int customerId, string planHandle, string reference)
    {
        using var deadline = new CancellationTokenSource(SettlementBudget, _clock);
        try
        {
            var found = await _billing.FindSubscriptionAsync(reference, deadline.Token);
            if (found is not null && found.CustomerId == customerId && found.PlanHandle == planHandle)
            {
                return found;
            }

            var subscriptions = await _billing.ListSubscriptionsAsync(customerId, deadline.Token);
            return subscriptions.FirstOrDefault(s => s.Reference == reference);
        }
        catch (BillingException ex)
        {
            _logger.LogWarning("Could not settle subscription attempt {Reference}: {Error}", reference, ex.Message);
            return null;
        }
    }

    /// <summary>Releases an unconfirmed claim once the shopper's subscriptions show it went through.</summary>
    private async Task SettleFromListingAsync(Subscriber subscriber, IReadOnlyList<CustomerSubscription> subscriptions)
    {
        var claim = await _claims.FindAsync(subscriber.CustomerReference);
        if (claim is not { Status: SubscriptionClaimStatus.OutcomeUnknown })
        {
            return;
        }

        if (claim.SubscriptionReference is null || subscriptions.Any(s => s.Reference == claim.SubscriptionReference))
        {
            await _claims.ReleaseAsync(claim);
        }
    }

    private CancellationTokenSource BoundedBy(CancellationToken cancellationToken)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        source.CancelAfter(OperationBudget);
        return source;
    }
}
