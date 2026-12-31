using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

public class SubscriptionService : ISubscriptionService
{
    // What a caller waits at most: ReadBudget for a read; for a subscribe, ReadBudget plus the gateway's own
    // bounds on its two writes (about 60 s in the worst case). The lease outlives that.
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ClaimLease = TimeSpan.FromMinutes(3);
    // How long the billing system gets to show a write we sent before its absence is believed.
    private static readonly TimeSpan SettlingPeriod = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan BusyWait = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan BusyPollInterval = TimeSpan.FromMilliseconds(250);

    private readonly IBillingGateway _gateway;
    private readonly IBillingClaimStore _claims;
    private readonly TimeProvider _clock;
    private readonly IAppLogger<SubscriptionService> _logger;

    public SubscriptionService(IBillingGateway gateway,
        IBillingClaimStore claims,
        TimeProvider clock,
        IAppLogger<SubscriptionService> logger)
    {
        _gateway = gateway;
        _claims = claims;
        _clock = clock;
        _logger = logger;
    }

    public Task<BillingPlanList> ListPlansAsync(CancellationToken cancellationToken = default) =>
        WithinBudgetAsync(_gateway.ListPlansAsync, cancellationToken);

    public Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default) =>
        WithinBudgetAsync(async ct =>
        {
            // Always asked of the billing system, never of a local row, so it survives losing the local database.
            var customerId = await _gateway.FindCustomerIdAsync(CustomerReferenceFor(userName), ct);
            return customerId is null
                ? Array.Empty<BillingSubscription>()
                : await _gateway.ListSubscriptionsAsync(customerId.Value, ct);
        }, cancellationToken);

    public Task<SubscribeResult> SubscribeAsync(BillingShopper shopper, string? planHandle, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            throw new BillingException(BillingFailure.InvalidRequest, "planHandle is required.");
        }

        return WithinBudgetAsync(async ct =>
        {
            var plan = await GetOfferedPlanAsync(planHandle.Trim(), ct);
            if (plan.RequiresPaymentMethod)
            {
                // Checked here because the billing system does not: enrolling without automatic collection, as this
                // shop does, gets past the plan's own requirement.
                throw new BillingException(BillingFailure.Rejected,
                    "This plan requires a payment method, which cannot be provided here yet.");
            }

            var customerReference = CustomerReferenceFor(shopper.UserName);
            var customerId = await EnsureCustomerAsync(shopper, customerReference, ct);

            var (subscription, created) = await WriteOnceAsync(
                $"subscription:{customerReference}:{plan.Handle}",
                (previousReference, token) => LookUpSubscriptionAsync(customerId, customerReference, plan.Handle, previousReference, token),
                reference => _gateway.CreateSubscriptionAsync(customerId, plan.Handle, reference),
                found => found.Id,
                ct);

            _logger.LogInformation("Subscription {SubscriptionId} ({Reference}) to plan {PlanHandle}: created = {Created}",
                subscription.Id, subscription.Reference ?? "", plan.Handle, created);
            return new SubscribeResult(subscription, created);
        }, cancellationToken);
    }

    /// <summary>
    /// The shopper's stable identity in the billing system. Derived from the user name because that survives a
    /// database rebuild (the user id does not), and normalized because the token carries the name as typed at login.
    /// </summary>
    public static string CustomerReferenceFor(string userName)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(userName.Normalize().ToUpperInvariant()));
        return "eshop-user-" + Convert.ToHexString(hash)[..32].ToLowerInvariant();
    }

    private async Task<BillingPlan> GetOfferedPlanAsync(string planHandle, CancellationToken cancellationToken)
    {
        var offered = await _gateway.ListPlansAsync(cancellationToken);
        var plan = offered.Plans.FirstOrDefault(p => string.Equals(p.Handle, planHandle, StringComparison.Ordinal));
        if (plan is not null)
        {
            return plan;
        }

        throw offered.IsComplete
            ? new BillingException(BillingFailure.PlanNotFound, "The requested subscription plan does not exist.")
            : new BillingException(BillingFailure.Unavailable, "The subscription plan could not be verified.");
    }

    private async Task<int> EnsureCustomerAsync(BillingShopper shopper, string customerReference, CancellationToken cancellationToken)
    {
        var existing = await _gateway.FindCustomerIdAsync(customerReference, cancellationToken);
        if (existing is not null)
        {
            return existing.Value;
        }

        var (customer, _) = await WriteOnceAsync(
            $"customer:{customerReference}",
            async (_, token) => new Lookup<CustomerId>(
                await _gateway.FindCustomerIdAsync(customerReference, token) is { } id ? new CustomerId(id) : null,
                customerReference, customerReference),
            async reference => new CustomerId(await _gateway.CreateCustomerAsync(NewCustomer(shopper, reference))),
            found => found.Value,
            cancellationToken);
        return customer.Value;
    }

    private static NewBillingCustomer NewCustomer(BillingShopper shopper, string reference)
    {
        // eShop accounts have no person name, and the billing system insists on one.
        var localPart = shopper.Email.Split('@')[0];
        return new NewBillingCustomer(reference,
            string.IsNullOrWhiteSpace(localPart) ? "eShop" : localPart, "Shopper", shopper.Email);
    }

    private async Task<Lookup<BillingSubscription>> LookUpSubscriptionAsync(int customerId, string customerReference,
        string planHandle, string? previousReference, CancellationToken cancellationToken)
    {
        var known = (await _gateway.ListSubscriptionsAsync(customerId, cancellationToken))
            .Where(s => s.PlanHandle == planHandle)
            .ToList();

        if (previousReference is not null && known.All(s => s.Reference != previousReference)
            && await _gateway.FindSubscriptionAsync(previousReference, cancellationToken) is { } previous)
        {
            known.Add(previous);
        }

        // Numbered, so that a cancelled subscription can be followed by a new one while a rerun of the same
        // attempt still arrives at the same reference.
        var prefix = $"{customerReference}-{planHandle}-";
        var last = known
            .Select(s => s.Reference is { } reference && reference.StartsWith(prefix, StringComparison.Ordinal)
                && int.TryParse(reference.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                ? number : 0)
            .DefaultIfEmpty()
            .Max();

        var live = known.Where(s => s.IsLive).OrderBy(s => s.CreatedAt).FirstOrDefault();
        return new Lookup<BillingSubscription>(live, live?.Reference,
            prefix + (last + 1).ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Performs a billing write at most once across concurrent requests and processes: claim, write, record.
    /// </summary>
    /// <param name="key">Identifies what is written.</param>
    /// <param name="lookUp">Asks the billing system whether it is already there, given the reference of an earlier attempt.</param>
    /// <param name="write">Sends the write with the given reference.</param>
    private async Task<(T Result, bool Created)> WriteOnceAsync<T>(string key,
        Func<string?, CancellationToken, Task<Lookup<T>>> lookUp,
        Func<string, Task<T>> write,
        Func<T, int> idOf,
        CancellationToken cancellationToken) where T : class
    {
        var waitUntil = _clock.GetUtcNow() + BusyWait;

        while (true)
        {
            var claim = await _claims.GetAsync(key, cancellationToken);

            var isLeased = claim is not null && claim.IsLeased(_clock.GetUtcNow());

            if (isLeased && claim!.State == BillingClaimState.InProgress)
            {
                if (_clock.GetUtcNow() >= waitUntil)
                {
                    throw AlreadyInProgress();
                }

                await Task.Delay(BusyPollInterval, _clock, cancellationToken);
                continue;
            }

            if (isLeased || claim?.State == BillingClaimState.Completed)
            {
                var seen = await lookUp(claim!.ProviderReference, cancellationToken);
                if (seen.Existing is not null)
                {
                    return (seen.Existing, false);
                }

                if (isLeased && seen.NextReference == claim.ProviderReference)
                {
                    // Sent recently and not visible yet. Sending it again could charge the shopper twice.
                    throw OutcomeUnknown();
                }
            }

            var previousReference = claim?.ProviderReference;
            if (claim is null)
            {
                claim = new BillingClaim(key, _clock.GetUtcNow() + ClaimLease);
                if (!await _claims.TryAddAsync(claim, cancellationToken))
                {
                    continue;
                }
            }
            else if (!await _claims.TryUpdateAsync(claim, c => c.Start(_clock.GetUtcNow() + ClaimLease), cancellationToken))
            {
                continue;
            }

            string reference;
            try
            {
                var current = await lookUp(previousReference, cancellationToken);
                if (current.Existing is not null)
                {
                    await RecordAsync(claim, c => c.Complete(current.ExistingReference,
                        idOf(current.Existing).ToString(CultureInfo.InvariantCulture), _clock.GetUtcNow()));
                    return (current.Existing, false);
                }

                reference = current.NextReference;
                if (!await _claims.TryUpdateAsync(claim, c => c.Send(reference, _clock.GetUtcNow() + ClaimLease), cancellationToken))
                {
                    throw AlreadyInProgress();
                }
            }
            catch
            {
                await ReleaseAsync(claim);   // nothing was sent
                throw;
            }

            T written;
            try
            {
                written = await write(reference);
            }
            catch (BillingException ex) when (ex.Failure != BillingFailure.OutcomeUnknown)
            {
                await ReleaseAsync(claim);   // definitely refused, so the next attempt may start afresh
                throw;
            }
            catch
            {
                await RecordAsync(claim, c => c.MarkUnknown(_clock.GetUtcNow() + SettlingPeriod));
                throw;
            }

            await RecordAsync(claim, c => c.Complete(reference,
                idOf(written).ToString(CultureInfo.InvariantCulture), _clock.GetUtcNow() + SettlingPeriod));
            return (written, true);
        }
    }

    private static BillingException AlreadyInProgress() => new(BillingFailure.AlreadyInProgress,
        "The same request is already being processed. Check your subscriptions in a moment.");

    private static BillingException OutcomeUnknown() => new(BillingFailure.OutcomeUnknown,
        "The billing system has not confirmed the request yet. Check your subscriptions in a moment before trying again.");

    // Bookkeeping after the fact must neither be cancelled by the caller nor replace the real result. If it fails,
    // the lease runs out and the next request settles the claim against the billing system.
    private async Task RecordAsync(BillingClaim claim, Action<BillingClaim> change)
    {
        try
        {
            if (!await _claims.TryUpdateAsync(claim, change, CancellationToken.None))
            {
                _logger.LogWarning("Billing claim {ClaimKey} was changed by another request", claim.Key);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Billing claim {ClaimKey} could not be recorded: {Error}", claim.Key, ex.GetType().Name);
        }
    }

    private async Task ReleaseAsync(BillingClaim claim)
    {
        try
        {
            await _claims.TryRemoveAsync(claim, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Billing claim {ClaimKey} could not be released: {Error}", claim.Key, ex.GetType().Name);
        }
    }

    private static async Task<T> WithinBudgetAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(ReadBudget);
        try
        {
            return await action(budget.Token);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Timeout, "The billing system did not answer in time.", ex);
        }
    }

    private sealed record Lookup<T>(T? Existing, string? ExistingReference, string NextReference) where T : class;

    private sealed record CustomerId(int Value);
}
