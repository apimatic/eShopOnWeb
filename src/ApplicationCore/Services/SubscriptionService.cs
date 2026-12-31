using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Mail;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

public class SubscriptionService : ISubscriptionService
{
    /// <summary>
    /// How long a claim is honored before its holder is presumed dead, and how long an unconfirmed write
    /// may still turn up. Must exceed <see cref="SubscribeBudget"/> plus the gateway's settlement time.
    /// </summary>
    public static readonly TimeSpan ClaimLease = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan SubscribeBudget = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan ClaimWait = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ClaimPollInterval = TimeSpan.FromMilliseconds(250);

    private readonly ISubscriptionBillingGateway _gateway;
    private readonly ISubscriptionClaimStore _claims;
    private readonly IShopperEmailLookup _emails;
    private readonly TimeProvider _time;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(ISubscriptionBillingGateway gateway,
        ISubscriptionClaimStore claims,
        IShopperEmailLookup emails,
        TimeProvider time,
        IAppLogger<SubscriptionService> logger)
    {
        _gateway = gateway;
        _claims = claims;
        _emails = emails;
        _time = time;
        _logger = logger;
    }

    public Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken = default) =>
        WithinAsync(ReadBudget, token => _gateway.ListPlansAsync(token), cancellationToken);

    public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string userName,
        CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));

        // Always read from the billing system: the local claim may be missing or out of date.
        return WithinAsync(ReadBudget, async token =>
        {
            var customer = await _gateway.FindCustomerAsync(BillingReferences.ForCustomer(userName), token);
            return customer is null
                ? Array.Empty<CustomerSubscription>()
                : await _gateway.ListSubscriptionsAsync(customer.Id, token);
        }, cancellationToken);
    }

    public async Task<SubscribeResult> SubscribeAsync(string userName, string planHandle,
        CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(userName, nameof(userName));
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new PlanNotOfferedException("A plan handle is required.");
        }

        using var budget = new CancellationTokenSource(SubscribeBudget, _time);
        using var untilClaimed = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
        try
        {
            var plan = await FindOfferedPlanAsync(planHandle.Trim(), untilClaimed.Token);
            var attempt = await ClaimAsync(BillingReferences.ForCustomer(userName), untilClaimed.Token);

            // From here on a caller who disconnects does not stop the work, so that its outcome is recorded.
            return await SubscribeWithClaimAsync(attempt, userName, plan, budget.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw BillingException.Unavailable(ex);
        }
    }

    private async Task<SubscriptionPlan> FindOfferedPlanAsync(string planHandle, CancellationToken cancellationToken)
    {
        var offered = await _gateway.ListPlansAsync(cancellationToken);
        var plan = offered.Plans.FirstOrDefault(candidate =>
            string.Equals(candidate.Handle, planHandle, StringComparison.OrdinalIgnoreCase));

        if (plan is null && offered.IsTruncated)
        {
            throw BillingException.Unavailable();
        }

        return plan ?? throw new PlanNotOfferedException("The requested plan is not offered.");
    }

    private async Task<SubscriptionClaimAttempt> ClaimAsync(string customerReference, CancellationToken cancellationToken)
    {
        var started = _time.GetTimestamp();
        while (true)
        {
            var attempt = await _claims.TryClaimAsync(customerReference, cancellationToken);
            if (attempt is not null)
            {
                return attempt;
            }

            if (_time.GetElapsedTime(started) >= ClaimWait)
            {
                throw AlreadyInProgress();
            }

            await Task.Delay(ClaimPollInterval, _time, cancellationToken);
        }
    }

    private async Task<SubscribeResult> SubscribeWithClaimAsync(SubscriptionClaimAttempt attempt, string userName,
        SubscriptionPlan plan, CancellationToken cancellationToken)
    {
        // Until an earlier unconfirmed write is settled, a failure here must not discard it.
        var unsettledSince = attempt.OutcomeUnknownSince;
        SubscribeResult result;
        BillingCustomer? customer;
        try
        {
            customer = await _gateway.FindCustomerAsync(attempt.CustomerReference, cancellationToken);
            var subscriptions = await ReadSubscriptionsAsync(attempt, customer, cancellationToken);

            var live = subscriptions.FirstOrDefault(subscription => subscription.IsLive && IsFor(subscription, plan));
            if (live is not null)
            {
                result = new SubscribeResult(live, Created: false);
            }
            else
            {
                // Without a reference, the earlier write got no further than creating the customer.
                var earlierWriteFound = attempt.PreviousReference is null
                    ? customer is not null
                    : subscriptions.Any(subscription => subscription.Reference == attempt.PreviousReference);
                if (unsettledSince is { } since && !earlierWriteFound && _time.GetUtcNow() - since < ClaimLease)
                {
                    throw new BillingException(BillingFailure.OutcomeUnknown,
                        "An earlier subscription request has not been confirmed yet. Please try again in a few minutes.");
                }

                unsettledSince = null;
                customer ??= await _gateway.CreateCustomerAsync(
                    await DescribeCustomerAsync(attempt.CustomerReference, userName), cancellationToken);

                var reference = BillingReferences.ForNextSubscription(attempt.CustomerReference, plan, subscriptions);
                if (!await _claims.RecordReferenceAsync(attempt, reference, cancellationToken))
                {
                    throw AlreadyInProgress();
                }

                var created = await _gateway.CreateSubscriptionAsync(
                    new NewSubscription(customer.Id, plan.Handle, reference), cancellationToken);
                result = new SubscribeResult(created, Created: true);
            }
        }
        catch (Exception ex)
        {
            if (ex is BillingException { Failure: BillingFailure.OutcomeUnknown })
            {
                unsettledSince ??= _time.GetUtcNow();
            }

            await SettleFailedClaimAsync(attempt, unsettledSince);
            throw;
        }

        await RecordCompletionAsync(attempt, customer!.Id, result.Subscription);
        return result;
    }

    private async Task<IReadOnlyList<CustomerSubscription>> ReadSubscriptionsAsync(SubscriptionClaimAttempt attempt,
        BillingCustomer? customer, CancellationToken cancellationToken)
    {
        if (customer is null)
        {
            return Array.Empty<CustomerSubscription>();
        }

        var subscriptions = await _gateway.ListSubscriptionsAsync(customer.Id, cancellationToken);
        if (attempt.PreviousReference is null
            || subscriptions.Any(subscription => subscription.Reference == attempt.PreviousReference))
        {
            return subscriptions;
        }

        // The last subscription this shop sent is not in the list; ask for it by name before trusting that.
        var previous = await _gateway.FindSubscriptionAsync(customer.Id, attempt.PreviousReference, cancellationToken);
        return previous is null ? subscriptions : subscriptions.Append(previous).ToList();
    }

    private static bool IsFor(CustomerSubscription subscription, SubscriptionPlan plan) =>
        string.Equals(subscription.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase)
        && (subscription.FamilyHandle is null
            || string.Equals(subscription.FamilyHandle, plan.FamilyHandle, StringComparison.OrdinalIgnoreCase));

    private async Task<NewBillingCustomer> DescribeCustomerAsync(string customerReference, string userName)
    {
        var email = await _emails.FindEmailAsync(userName);
        if (string.IsNullOrWhiteSpace(email))
        {
            email = userName.Trim();
        }

        if (!MailAddress.TryCreate(email, out var address))
        {
            throw new BillingException(BillingFailure.Rejected,
                "Your account needs an email address before you can subscribe.");
        }

        // The shop does not know shoppers' names, but the billing system requires both parts.
        return new NewBillingCustomer(customerReference, address.User, "Shopper", address.Address);
    }

    /// <summary>Bookkeeping must not hide the failure that is about to be reported.</summary>
    private async Task SettleFailedClaimAsync(SubscriptionClaimAttempt attempt, DateTimeOffset? unsettledSince)
    {
        try
        {
            if (unsettledSince is { } since)
            {
                _logger.LogWarning("Subscribe outcome unknown for {CustomerReference}", attempt.CustomerReference);
                await _claims.MarkOutcomeUnknownAsync(attempt, since);
            }
            else
            {
                await _claims.ReleaseAsync(attempt);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Could not settle the claim of {CustomerReference}; it lapses after {Lease}: {Error}",
                attempt.CustomerReference, ClaimLease, ex);
        }
    }

    /// <summary>The subscription exists by now, so failing to record it must not fail the request.</summary>
    private async Task RecordCompletionAsync(SubscriptionClaimAttempt attempt, int customerId, CustomerSubscription subscription)
    {
        try
        {
            await _claims.CompleteAsync(attempt, customerId, subscription.Id, subscription.Reference);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Could not record subscription {SubscriptionId} for {CustomerReference}: {Error}",
                subscription.Id, attempt.CustomerReference, ex);
        }
    }

    private async Task<T> WithinAsync<T>(TimeSpan budget, Func<CancellationToken, Task<T>> read,
        CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(budget, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        try
        {
            return await read(linked.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw BillingException.Unavailable(ex);
        }
    }

    private static DuplicateException AlreadyInProgress() =>
        new("A subscription request for this account is already being processed.");
}
