using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

public class SubscriptionService : ISubscriptionService
{
    private const string InProgressMessage = "This request is already being processed. Please try again shortly.";
    private const string TimedOutMessage = "The billing provider did not answer in time. Please try again shortly.";

    private readonly IBillingGateway _gateway;
    private readonly IBillingClaimStore _claims;
    private readonly SubscriptionTimings _timings;
    private readonly TimeProvider _timeProvider;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway gateway,
        IBillingClaimStore claims,
        SubscriptionTimings timings,
        TimeProvider timeProvider,
        IAppLogger<SubscriptionService> logger)
    {
        _gateway = gateway;
        _claims = claims;
        _timings = timings;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public Task<SubscriptionPlanList> GetPlansAsync(CancellationToken cancellationToken = default) =>
        WithinAsync(_timings.ReadBudget, _gateway.ListPlansAsync, cancellationToken);

    public Task<IReadOnlyList<CustomerSubscription>> GetSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        Guard.Against.Null(subscriber, nameof(subscriber));

        // Starts from the shopper's identity rather than from a local record, so nothing is lost when local data is.
        return WithinAsync(_timings.ReadBudget, async ct =>
        {
            var customer = await _gateway.FindCustomerAsync(CustomerReference(subscriber), ct);
            return customer is null
                ? Array.Empty<CustomerSubscription>()
                : await _gateway.ListSubscriptionsAsync(customer.Id, ct);
        }, cancellationToken);
    }

    public Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string? planHandle, CancellationToken cancellationToken = default)
    {
        Guard.Against.Null(subscriber, nameof(subscriber));

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new BillingException(BillingErrorKind.InvalidRequest,
                "planHandle is required. Use a handle returned by GET /api/subscription-plans.");
        }

        return WithinAsync(_timings.SubscribeBudget, ct => SubscribeCoreAsync(subscriber, planHandle.Trim(), ct), cancellationToken);
    }

    private async Task<SubscribeResult> SubscribeCoreAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken)
    {
        var plan = await GetOfferedPlanAsync(planHandle, cancellationToken);
        var customer = await EnsureCustomerAsync(subscriber, cancellationToken);
        var subscriptions = await _gateway.ListSubscriptionsAsync(customer.Id, cancellationToken);

        var existing = subscriptions.FirstOrDefault(s => s.PlanHandle == plan.Handle && !s.HasEnded);
        if (existing is not null)
        {
            return new SubscribeResult(await SettleExistingAsync(existing, cancellationToken), Created: false);
        }

        var reference = NextSubscriptionReference(customer.Reference, plan.Handle, subscriptions);
        var (subscription, created) = await CreateOnceAsync(
            SubscriptionClaimId(reference),
            ct => _gateway.FindSubscriptionAsync(reference, ct),
            () => _gateway.CreateSubscriptionAsync(customer.Id, plan.Handle, reference),
            s => s.Id,
            cancellationToken);

        _logger.LogInformation("Subscription {SubscriptionId} ({Reference}) {Outcome}.",
            subscription.Id, reference, created ? "created" : "already existed");
        return new SubscribeResult(subscription, created);
    }

    private async Task<SubscriptionPlan> GetOfferedPlanAsync(string planHandle, CancellationToken cancellationToken)
    {
        // The provider would accept any product on the site; only the plans we offer may be subscribed to.
        var offered = await _gateway.ListPlansAsync(cancellationToken);
        var plan = offered.Plans.FirstOrDefault(p => p.Handle == planHandle);

        if (plan is null)
        {
            throw offered.Truncated
                ? new BillingException(BillingErrorKind.Unavailable, "The plan could not be verified. Please try again later.")
                : new BillingException(BillingErrorKind.PlanNotFound, "The requested subscription plan is not available.");
        }

        if (plan.RequiresPaymentMethod)
        {
            throw new BillingException(BillingErrorKind.PaymentMethodRequired,
                "This plan requires a payment method and cannot be subscribed to here.");
        }

        return plan;
    }

    private async Task<BillingCustomer> EnsureCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken)
    {
        var reference = CustomerReference(subscriber);
        var existing = await _gateway.FindCustomerAsync(reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        // The shop does not know shoppers' names, but the provider requires both.
        var firstName = subscriber.Email.Split('@')[0];
        var newCustomer = new NewBillingCustomer(reference,
            string.IsNullOrWhiteSpace(firstName) ? "eShop" : firstName, "Shopper", subscriber.Email);

        var (customer, created) = await CreateOnceAsync(
            $"customer:{reference}",
            ct => _gateway.FindCustomerAsync(reference, ct),
            () => _gateway.CreateCustomerAsync(newCustomer),
            c => c.Id,
            cancellationToken);

        _logger.LogInformation("Billing customer {CustomerId} ({Reference}) {Outcome}.",
            customer.Id, reference, created ? "created" : "already existed");
        return customer;
    }

    /// <summary>
    /// Performs a provider write at most once per <paramref name="claimId"/>: claim, write, record. Requests that
    /// lose the claim wait for the winner and share its result.
    /// </summary>
    private async Task<(T Resource, bool Created)> CreateOnceAsync<T>(string claimId,
        Func<CancellationToken, Task<T?>> find,
        Func<Task<T>> create,
        Func<T, int> getId,
        CancellationToken cancellationToken) where T : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        var claim = await _claims.TryClaimAsync(claimId);
        if (claim is null)
        {
            (claim, var existing) = await AwaitHolderAsync(claimId, find, getId, cancellationToken);
            if (existing is not null)
            {
                return (existing, false);
            }
        }

        // From here on the claim is ours, and neither the budget nor a disconnecting caller interrupts the work.
        T resource;
        var created = true;
        try
        {
            resource = await create();
        }
        catch (Exception ex)
        {
            (resource, created) = await SettleFailedCreateAsync(claim!, find, getId, ex);
        }

        await RecordAsync(() => _claims.CompleteAsync(claim!, getId(resource).ToString()), claimId);
        return (resource, created);
    }

    /// <summary>
    /// Handles a claim held by someone else.
    /// </summary>
    /// <returns>Either the existing resource, or a claim that is now ours because the holder gave up or vanished.</returns>
    private async Task<(BillingClaim? Claim, T? Existing)> AwaitHolderAsync<T>(string claimId,
        Func<CancellationToken, Task<T?>> find,
        Func<T, int> getId,
        CancellationToken cancellationToken) where T : class
    {
        var waitingSince = _timeProvider.GetTimestamp();
        while (true)
        {
            var held = await _claims.FindAsync(claimId, cancellationToken);
            if (held is null)
            {
                // Released: the holder's write was refused, so ours may be tried.
                var claim = await _claims.TryClaimAsync(claimId);
                if (claim is not null)
                {
                    return (claim, null);
                }
            }
            else
            {
                var expired = _timeProvider.GetUtcNow() - held.ClaimedAt > _timings.ClaimExpiry;
                if (held.State != BillingClaimState.Pending || expired)
                {
                    var existing = await find(cancellationToken);
                    if (existing is not null)
                    {
                        if (held.State != BillingClaimState.Completed)
                        {
                            await RecordAsync(() => _claims.CompleteAsync(held, getId(existing).ToString()), claimId);
                        }
                        return (null, existing);
                    }

                    if (expired)
                    {
                        var claim = await _claims.TryTakeOverAsync(held);
                        if (claim is not null)
                        {
                            _logger.LogWarning("Took over abandoned billing claim {ClaimId}.", claimId);
                            return (claim, null);
                        }
                    }
                }
            }

            if (_timeProvider.GetElapsedTime(waitingSince) >= _timings.DuplicateWait)
            {
                throw new DuplicateException(InProgressMessage);
            }

            await Task.Delay(_timings.PollInterval, _timeProvider, cancellationToken);
        }
    }

    /// <summary>
    /// Establishes what a failed create left behind. Returns the resource if the provider holds it after all;
    /// otherwise throws, keeping the claim unless the provider definitely did not apply the write.
    /// </summary>
    private async Task<(T Resource, bool Created)> SettleFailedCreateAsync<T>(BillingClaim claim,
        Func<CancellationToken, Task<T?>> find,
        Func<T, int> getId,
        Exception failure) where T : class
    {
        var refused = failure is BillingException { Kind: not BillingErrorKind.OutcomeUnknown };
        T? found = null;
        using (var settling = new CancellationTokenSource(_timings.SettleBudget, _timeProvider))
        {
            try
            {
                found = await find(settling.Token);
                if (found is null && !refused)
                {
                    // The provider may still have been working on it.
                    await Task.Delay(_timings.PollInterval, _timeProvider, settling.Token);
                    found = await find(settling.Token);
                }
            }
            catch (Exception ex) when (ex is BillingException or OperationCanceledException)
            {
                _logger.LogWarning("Could not check the outcome of billing claim {ClaimId}: {Reason}", claim.Id, ex.Message);
            }
        }

        if (found is not null)
        {
            _logger.LogInformation("Billing claim {ClaimId} settled: the provider holds {ProviderId}.", claim.Id, getId(found));
            return (found, !refused);
        }

        if (refused)
        {
            await RecordAsync(() => _claims.ReleaseAsync(claim), claim.Id);
            ExceptionDispatchInfo.Throw(failure);
        }

        _logger.LogWarning("Outcome of billing claim {ClaimId} is still unknown; the next attempt will settle it.", claim.Id);
        await RecordAsync(() => _claims.MarkOutcomeUnknownAsync(claim), claim.Id);
        throw failure as BillingException
            ?? new BillingException(BillingErrorKind.OutcomeUnknown, "Your request is still being confirmed. Please try again shortly.", failure);
    }

    /// <summary>
    /// Settles the claim, if one is still open, behind a subscription found at the provider. The provider lists a
    /// subscription while it is still being created, without a billing date; waiting for the holder avoids
    /// confirming that half-finished view.
    /// </summary>
    private async Task<CustomerSubscription> SettleExistingAsync(CustomerSubscription subscription, CancellationToken cancellationToken)
    {
        if (subscription.Reference is not { } reference)
        {
            return subscription;
        }

        var claimId = SubscriptionClaimId(reference);
        if (await _claims.FindAsync(claimId, cancellationToken) is not { State: not BillingClaimState.Completed })
        {
            return subscription;
        }

        var (claim, settled) = await AwaitHolderAsync(claimId,
            ct => _gateway.FindSubscriptionAsync(reference, ct), s => s.Id, cancellationToken);
        if (claim is not null)
        {
            await RecordAsync(() => _claims.CompleteAsync(claim, subscription.Id.ToString()), claimId);
        }

        return settled ?? subscription;
    }

    /// <summary>
    /// Updates a claim after the provider has answered. A failure here must not turn that answer into an error:
    /// the claim then simply expires and is settled against the provider by the next attempt.
    /// </summary>
    private async Task RecordAsync(Func<Task> update, string claimId)
    {
        try
        {
            await update();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Could not update billing claim {ClaimId}: {Reason}", claimId, ex.Message);
        }
    }

    private async Task<T> WithinAsync<T>(TimeSpan budget, Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(budget, _timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancellationToken);
        try
        {
            return await operation(linked.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingException(BillingErrorKind.Unavailable, TimedOutMessage, ex);
        }
    }

    /// <summary>
    /// The shopper's identity at the provider. User names are case-insensitive in Identity, while tokens carry
    /// them as typed, so they are normalised first.
    /// </summary>
    public static string CustomerReference(Subscriber subscriber)
    {
        var normalized = subscriber.UserName.Trim().ToUpperInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        return $"eshopweb-{hash[..32].ToLowerInvariant()}";
    }

    /// <summary>
    /// The first reference not used by any of the customer's subscriptions, ended ones included. Concurrent
    /// requests arrive at the same value, while re-subscribing after a cancellation gets a new one.
    /// </summary>
    private static string NextSubscriptionReference(string customerReference, string planHandle, IReadOnlyList<CustomerSubscription> subscriptions)
    {
        var used = subscriptions.Select(s => s.Reference).ToHashSet();
        var number = 1;
        while (used.Contains($"{customerReference}-{planHandle}-{number}"))
        {
            number++;
        }

        return $"{customerReference}-{planHandle}-{number}";
    }

    private static string SubscriptionClaimId(string reference) => $"subscription:{reference}";
}
