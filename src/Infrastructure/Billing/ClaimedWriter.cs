using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>One kind of provider record: how to find it by our reference, and how to create it.</summary>
internal sealed record ClaimedWrite<T>(
    string Kind,
    string Reference,
    Func<CancellationToken, Task<T?>> Find, // null means "does not exist"; anything less certain is an exception
    Func<Task<T>> Create,
    Func<T, int> IdOf) where T : class
{
    /// <summary>
    /// True when the provider itself refuses a second record with the same reference, so that an
    /// unsettled create may be repeated without waiting out the grace period.
    /// </summary>
    public bool ProviderRefusesDuplicates { get; init; }
}

/// <param name="Record">Null when the provider has not confirmed the record yet.</param>
/// <param name="CreatedHere">True when this call created the record.</param>
internal sealed record ClaimedWriteResult<T>(T? Record, bool CreatedHere) where T : class;

/// <summary>
/// Sends a create to the provider at most once at a time per reference: claim, call, record the result.
/// When the outcome of the call is unclear, it is looked up instead of being reported as a failure.
/// </summary>
internal sealed class ClaimedWriter
{
    private const int MaxRounds = 3;

    private readonly BillingClaimStore _claims;
    private readonly BillingTimings _timings;
    private readonly TimeProvider _clock;
    private readonly ILogger<ClaimedWriter> _logger;

    public ClaimedWriter(BillingClaimStore claims, BillingTimings timings, TimeProvider clock, ILogger<ClaimedWriter> logger)
    {
        _claims = claims;
        _timings = timings;
        _clock = clock;
        _logger = logger;
    }

    /// <param name="write">The record to create.</param>
    /// <param name="cancellationToken">
    /// Honoured until the claim is taken. From then on the work runs to its end, even if the caller has gone.
    /// </param>
    public async Task<ClaimedWriteResult<T>> ExecuteAsync<T>(ClaimedWrite<T> write, CancellationToken cancellationToken) where T : class
    {
        for (var round = 0; round < MaxRounds; round++)
        {
            var claim = await _claims.TryClaimAsync(write.Kind, write.Reference, cancellationToken);
            if (claim is not null)
            {
                return await CreateAsync(write, claim);
            }

            var held = await WaitForOwnerAsync(write.Kind, write.Reference, cancellationToken);
            if (held is null)
            {
                continue; // released: the owner's request was refused, ours may be sent
            }

            T? record;
            try
            {
                record = await FindWithinBudgetAsync(write, _timings.SettleBudget, cancellationToken);
            }
            catch (SubscriptionBillingException ex) when (ex.Error == SubscriptionBillingError.TryAgainLater)
            {
                break; // the provider is still working on it
            }

            if (record is not null)
            {
                if (held.Status != BillingClaimStatus.Completed)
                {
                    await RecordCompletionAsync(held, write.IdOf(record));
                }

                return new ClaimedWriteResult<T>(record, CreatedHere: false);
            }

            var mayTakeOver = IsPastGrace(held)
                || (held.Status == BillingClaimStatus.Unknown && write.ProviderRefusesDuplicates);
            if (!mayTakeOver)
            {
                break;
            }

            // Whether or not this release succeeds, the next round starts from what is there by then.
            await _claims.TryReleaseAsync(held);
        }

        return new ClaimedWriteResult<T>(null, CreatedHere: false);
    }

    /// <summary>Settles a claim that was left open. Returns false when it is still open afterwards.</summary>
    public async Task<bool> SettleAsync(BillingClaim claim, Func<CancellationToken, Task<int?>> findId, CancellationToken cancellationToken)
    {
        var providerId = await findId(cancellationToken);
        if (providerId is not null)
        {
            return await _claims.TryCompleteAsync(claim, providerId.Value);
        }

        return IsPastGrace(claim) && await _claims.TryReleaseAsync(claim);
    }

    private async Task<ClaimedWriteResult<T>> CreateAsync<T>(ClaimedWrite<T> write, BillingClaim claim) where T : class
    {
        try
        {
            var created = await write.Create();
            await RecordCompletionAsync(claim, write.IdOf(created));
            _logger.LogInformation("Created {Kind} {Reference} at Maxio with id {ProviderId}",
                write.Kind, write.Reference, write.IdOf(created));
            return new ClaimedWriteResult<T>(created, CreatedHere: true);
        }
        catch (SubscriptionBillingException ex) when (ex.OutcomeUnknown)
        {
            // The provider may have acted. Ask it, rather than reporting a failure that may not be one.
            var record = await FindAfterUnclearWriteAsync(write);
            if (record is not null)
            {
                await RecordCompletionAsync(claim, write.IdOf(record));
                _logger.LogInformation("Confirmed {Kind} {Reference} at Maxio with id {ProviderId} after an unclear response",
                    write.Kind, write.Reference, write.IdOf(record));
                return new ClaimedWriteResult<T>(record, CreatedHere: true);
            }

            await RecordAsync(claim, () => _claims.TryMarkUnknownAsync(claim));
            _logger.LogWarning("The outcome of creating {Kind} {Reference} at Maxio is unknown; it will be settled later",
                write.Kind, write.Reference);
            return new ClaimedWriteResult<T>(null, CreatedHere: false);
        }
        catch (SubscriptionBillingException ex)
        {
            // Refused. One legitimate reason is that the record exists already, without a claim of ours.
            var record = ex.Error == SubscriptionBillingError.Rejected ? await TryFindAsync(write, _timings.SettleBudget) : null;
            if (record is not null)
            {
                await RecordCompletionAsync(claim, write.IdOf(record));
                return new ClaimedWriteResult<T>(record, CreatedHere: false);
            }

            await RecordAsync(claim, () => _claims.TryReleaseAsync(claim));
            throw;
        }
    }

    private async Task<BillingClaim?> WaitForOwnerAsync(string kind, string reference, CancellationToken cancellationToken)
    {
        var waitUntil = _clock.GetUtcNow() + _timings.OwnerWait;
        while (true)
        {
            var claim = await _claims.FindAsync(kind, reference, cancellationToken);
            if (claim is null
                || claim.Status != BillingClaimStatus.InProgress
                || IsPastGrace(claim)
                || _clock.GetUtcNow() >= waitUntil)
            {
                return claim;
            }

            await Task.Delay(_timings.OwnerPollInterval, _clock, cancellationToken);
        }
    }

    /// <summary>The write may still be on its way, so one negative answer is not enough.</summary>
    private async Task<T?> FindAfterUnclearWriteAsync<T>(ClaimedWrite<T> write) where T : class
    {
        var giveUpAt = _clock.GetUtcNow() + _timings.SettleBudget;
        while (true)
        {
            var remaining = giveUpAt - _clock.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                return null;
            }

            var record = await TryFindAsync(write, remaining);
            if (record is not null)
            {
                return record;
            }

            await Task.Delay(_timings.SettlePollInterval, _clock);
        }
    }

    private async Task<T?> TryFindAsync<T>(ClaimedWrite<T> write, TimeSpan budget) where T : class
    {
        try
        {
            return await FindWithinBudgetAsync(write, budget, CancellationToken.None);
        }
        catch (SubscriptionBillingException)
        {
            return null; // logged where it was raised; the claim keeps the question open
        }
    }

    private Task<T?> FindWithinBudgetAsync<T>(ClaimedWrite<T> write, TimeSpan budget, CancellationToken cancellationToken) where T : class =>
        ReadBudget.RunAsync(budget, _clock, write.Find, cancellationToken);

    private Task RecordCompletionAsync(BillingClaim claim, int providerId) =>
        RecordAsync(claim, () => _claims.TryCompleteAsync(claim, providerId));

    /// <summary>
    /// The provider has already answered at this point. Failing to note that down must not change what the
    /// shopper is told: the claim then stays open and is settled later.
    /// </summary>
    private async Task RecordAsync(BillingClaim claim, Func<Task> record)
    {
        try
        {
            await record();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not update the claim for {Kind} {Reference}; it will be settled later",
                claim.Kind, claim.Reference);
        }
    }

    private bool IsPastGrace(BillingClaim claim) => claim.ClaimedAt + _timings.ClaimGrace <= _clock.GetUtcNow();
}
