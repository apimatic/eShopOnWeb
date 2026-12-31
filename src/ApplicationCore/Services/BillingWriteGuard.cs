using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>A create at the billing provider, and how to recognise its result afterwards.</summary>
/// <param name="FindAsync">Looks the result up by <paramref name="Reference"/>; null when there is none.</param>
/// <param name="LoadAsync">Loads a result recorded earlier by its provider id; null when it no longer exists.</param>
internal sealed record BillingWrite<T>(
    BillingClaimKind Kind,
    string Reference,
    string CustomerReference,
    Func<CancellationToken, Task<T?>> FindAsync,
    Func<int, CancellationToken, Task<T?>> LoadAsync,
    Func<Task<T>> CreateAsync,
    Func<T, int> IdOf) where T : class;

/// <param name="Value">Null when the outcome could not be established yet.</param>
/// <param name="Created">True when this very call created it.</param>
internal readonly record struct BillingWriteResult<T>(T? Value, bool Created) where T : class;

/// <summary>
/// Performs a create at most once per reference, across threads, servers and restarts:
/// claim it in the database, call the provider, record the result.
/// </summary>
internal sealed class BillingWriteGuard
{
    private readonly IBillingClaimStore _claims;
    private readonly SubscriptionTimings _timings;
    private readonly TimeProvider _clock;
    private readonly IAppLogger<SubscriptionService> _logger;

    public BillingWriteGuard(IBillingClaimStore claims, SubscriptionTimings timings, TimeProvider clock, IAppLogger<SubscriptionService> logger)
    {
        _claims = claims;
        _timings = timings;
        _clock = clock;
        _logger = logger;
    }

    public async Task<BillingWriteResult<T>> CreateOnceAsync<T>(BillingWrite<T> write, ProviderReadBudget reads, CancellationToken cancellationToken)
        where T : class
    {
        var waitUntil = _clock.GetUtcNow() + _timings.ClaimWait;
        do
        {
            var claim = new BillingClaim(write.Kind, write.Reference, write.CustomerReference, _clock.GetUtcNow());
            if (await _claims.TryAddAsync(claim, cancellationToken))
            {
                return await SendAsync(claim, write, reads);
            }

            // Somebody else holds, or held, this claim.
            var existing = await _claims.FindAsync(claim.Id, cancellationToken);
            if (existing is not null)
            {
                var isStale = existing.IsStale(_clock.GetUtcNow(), _timings.ClaimLease);

                if (existing.Status == BillingClaimStatus.Completed)
                {
                    var recorded = await reads.RunAsync(ct => write.LoadAsync(existing.ProviderId!.Value, ct));
                    if (recorded is not null || !isStale)
                    {
                        // Recorded moments ago but not readable yet: not a reason to create another one.
                        return new(recorded, Created: false);
                    }
                }
                else if (existing.Status == BillingClaimStatus.Unknown && !isStale)
                {
                    var landed = await reads.RunAsync(write.FindAsync);
                    if (landed is not null)
                    {
                        await RecordAsync(existing, write.IdOf(landed));
                    }
                    return new(landed, Created: false);
                }

                if (isStale)
                {
                    existing.TakeOver(_clock.GetUtcNow());
                    if (await _claims.TryUpdateAsync(existing, cancellationToken))
                    {
                        _logger.LogWarning("Taking over the abandoned billing claim {ClaimId}.", existing.Id);
                        return await SendAsync(existing, write, reads);
                    }
                }
            }

            await Task.Delay(_timings.ClaimPollInterval, cancellationToken);
        }
        while (_clock.GetUtcNow() < waitUntil);

        return new(null, Created: false);
    }

    /// <summary>Runs while holding <paramref name="claim"/>; every way out settles, keeps or releases it.</summary>
    private async Task<BillingWriteResult<T>> SendAsync<T>(BillingClaim claim, BillingWrite<T> write, ProviderReadBudget reads)
        where T : class
    {
        T? result;
        var created = false;
        try
        {
            // Always look before writing. The claim store may have been reset, or an earlier owner of this
            // claim may have died after the provider acted; the provider is the one that knows.
            result = await reads.RunAsync(write.FindAsync);
            if (result is null)
            {
                (result, created) = await CreateOrAdoptAsync(write, reads);
            }
        }
        catch (BillingOutcomeUnknownException)
        {
            // The write may have landed: find out before saying anything to the caller.
            result = await SettleAsync(write);
            created = result is not null;
            if (result is null)
            {
                _logger.LogWarning("The outcome of billing claim {ClaimId} is still unknown; a later request will settle it.", claim.Id);
                claim.MarkUnknown(_clock.GetUtcNow());
                await UpdateQuietlyAsync(claim);
                return new(null, Created: false);
            }
        }
        catch
        {
            // Nothing was created: let the next attempt through.
            await ReleaseQuietlyAsync(claim);
            throw;
        }

        await RecordAsync(claim, write.IdOf(result));
        return new(result, created);
    }

    private static async Task<(T Result, bool Created)> CreateOrAdoptAsync<T>(BillingWrite<T> write, ProviderReadBudget reads) where T : class
    {
        try
        {
            return (await write.CreateAsync(), true);
        }
        catch (BillingException ex) when (ex.Failure == BillingFailure.Rejected)
        {
            // "Reference already taken" means someone with another claim store got there first.
            var taken = await reads.RunAsync(write.FindAsync);
            if (taken is null)
            {
                throw;
            }
            return (taken, false);
        }
    }

    /// <summary>
    /// Looks for a write whose response was lost. Independent of the caller's token: a shopper closing the
    /// tab must not leave the outcome unsettled.
    /// </summary>
    private async Task<T?> SettleAsync<T>(BillingWrite<T> write) where T : class
    {
        using var cts = new CancellationTokenSource(_timings.SettleBudget);
        try
        {
            for (var attempt = 1; attempt <= _timings.SettleAttempts; attempt++)
            {
                if (attempt > 1)
                {
                    await Task.Delay(_timings.SettleDelay, cts.Token);
                }

                try
                {
                    var landed = await write.FindAsync(cts.Token);
                    if (landed is not null)
                    {
                        return landed;
                    }
                }
                catch (BillingException)
                {
                    // The provider is probably still in trouble; the next attempt may get through.
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Out of time.
        }
        return null;
    }

    public async Task RecordAsync(BillingClaim claim, int providerId)
    {
        claim.Complete(providerId, _clock.GetUtcNow());
        await UpdateQuietlyAsync(claim);
    }

    // Bookkeeping after the provider has acted must not turn a success into an error. If it fails, the claim
    // stays behind unfinished and is settled by a later request once its lease runs out.
    private async Task UpdateQuietlyAsync(BillingClaim claim)
    {
        try
        {
            if (!await _claims.TryUpdateAsync(claim, CancellationToken.None))
            {
                _logger.LogWarning("Billing claim {ClaimId} was changed by another request.", claim.Id);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Could not record billing claim {ClaimId}: {Error}", claim.Id, ex.Message);
        }
    }

    private async Task ReleaseQuietlyAsync(BillingClaim claim)
    {
        try
        {
            await _claims.TryRemoveAsync(claim, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Could not release billing claim {ClaimId}: {Error}", claim.Id, ex.Message);
        }
    }
}
