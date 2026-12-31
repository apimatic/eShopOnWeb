using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

/// <summary>
/// Makes a billing write happen at most once per reference: claim it in our own store, send it, record the result.
/// When a result is lost, asks the provider whether the write landed instead of guessing.
/// </summary>
public class ClaimedBillingWriter
{
    private readonly IBillingClaimStore _claims;
    private readonly TimeProvider _clock;
    private readonly BillingTimings _timings;
    private readonly IAppLogger<ClaimedBillingWriter> _logger;

    public ClaimedBillingWriter(IBillingClaimStore claims, TimeProvider clock, BillingTimings timings,
        IAppLogger<ClaimedBillingWriter> logger)
    {
        _claims = claims;
        _clock = clock;
        _timings = timings;
        _logger = logger;
    }

    /// <param name="Value">The provider's record, or null when its existence is still being settled.</param>
    /// <param name="Created">True when this call created the record.</param>
    public record Result<T>(T? Value, bool Created) where T : class;

    /// <param name="find">Looks the record up at the provider by the claim's reference; null means it definitely does not exist.</param>
    /// <param name="create">Sends the write once.</param>
    /// <param name="cancellationToken">Stops the waiting. It no longer applies once the write is being sent.</param>
    public async Task<Result<T>> WriteOnceAsync<T>(
        string scope,
        BillingClaimKind kind,
        string reference,
        string customerReference,
        Func<CancellationToken, Task<T?>> find,
        Func<Task<T>> create,
        Func<T, int> providerId,
        CancellationToken cancellationToken) where T : class
    {
        var giveUpAt = _clock.GetUtcNow() + _timings.DuplicateWait;

        while (true)
        {
            var claim = new BillingClaim(scope, kind, reference, customerReference, _clock.GetUtcNow(), _timings.ClaimLease);
            if (await _claims.TryClaimAsync(claim, cancellationToken))
            {
                return await SendAsync(claim, find, create, providerId);
            }

            // Another request got here first. Gone again by now means its write was refused: try to claim once more.
            var held = await _claims.GetAsync(claim.Id, cancellationToken);
            if (held != null)
            {
                // Read the clock before asking the provider: only an answer from after the expiry may free the claim.
                var expired = held.IsExpired(_clock.GetUtcNow());
                if (expired || held.State != BillingClaimState.Pending)
                {
                    var found = await find(cancellationToken);
                    if (found != null)
                    {
                        if (held.State != BillingClaimState.Completed)
                        {
                            await RecordAsync(held, c => c.Complete(providerId(found), _clock.GetUtcNow(), _timings.ClaimLease));
                        }
                        return new Result<T>(found, Created: false);
                    }

                    if (expired && await _claims.TryUpdateAsync(held, c => c.Renew(_clock.GetUtcNow(), _timings.ClaimLease), cancellationToken))
                    {
                        _logger.LogWarning("Billing claim {ClaimId} expired without a record at the provider; taking it over", held.Id);
                        return await SendAsync(held, find, create, providerId);
                    }

                    if (held.State == BillingClaimState.Unknown)
                    {
                        return new Result<T>(null, Created: false);
                    }
                }
            }

            if (_clock.GetUtcNow() >= giveUpAt)
            {
                return new Result<T>(null, Created: false);
            }
            await Task.Delay(_timings.DuplicatePollInterval, _clock, cancellationToken);
        }
    }

    private async Task<Result<T>> SendAsync<T>(
        BillingClaim claim,
        Func<CancellationToken, Task<T?>> find,
        Func<Task<T>> create,
        Func<T, int> providerId) where T : class
    {
        T created;
        try
        {
            created = await create();
        }
        catch (BillingException ex) when (ex.Failure is BillingFailure.OutcomeUnknown or BillingFailure.Rejected)
        {
            // A lost result may have landed, and a refusal may mean "that reference is taken": ask before concluding.
            var found = await TryFindAsync(claim, find);
            if (found != null)
            {
                _logger.LogWarning("Billing write {ClaimId} settled by lookup after: {Failure}", claim.Id, ex.Failure);
                await RecordAsync(claim, c => c.Complete(providerId(found), _clock.GetUtcNow(), _timings.ClaimLease));
                return new Result<T>(found, Created: ex.Failure == BillingFailure.OutcomeUnknown);
            }

            if (ex.Failure == BillingFailure.Rejected)
            {
                await ReleaseAsync(claim);
                throw;
            }

            _logger.LogWarning("Billing write {ClaimId} has an unknown outcome; left for the sweeper to settle", claim.Id);
            await RecordAsync(claim, c => c.MarkUnknown(_clock.GetUtcNow(), _timings.ClaimLease));
            return new Result<T>(null, Created: false);
        }
        catch (BillingException)
        {
            // Every other billing failure means the provider did not act.
            await ReleaseAsync(claim);
            throw;
        }
        catch (Exception)
        {
            // Not a failure we understand, so it says nothing about whether the write landed.
            await RecordAsync(claim, c => c.MarkUnknown(_clock.GetUtcNow(), _timings.ClaimLease));
            throw;
        }

        await RecordAsync(claim, c => c.Complete(providerId(created), _clock.GetUtcNow(), _timings.ClaimLease));
        return new Result<T>(created, Created: true);
    }

    private async Task<T?> TryFindAsync<T>(BillingClaim claim, Func<CancellationToken, Task<T?>> find) where T : class
    {
        using var budget = new CancellationTokenSource(_timings.SettleBudget, _clock);
        try
        {
            return await find(budget.Token);
        }
        catch (Exception ex) when (ex is BillingException or OperationCanceledException)
        {
            _logger.LogWarning("Could not look up billing write {ClaimId}: {Reason}", claim.Id, ex.Message);
            return null;
        }
    }

    // The provider has already answered by the time these run. If our own store fails now, the claim simply stays
    // as it was and is settled from the provider when its lease ends, so the caller still gets the real result.
    private async Task RecordAsync(BillingClaim claim, Action<BillingClaim> change)
    {
        try
        {
            if (!await _claims.TryUpdateAsync(claim, change, CancellationToken.None))
            {
                _logger.LogWarning("Billing claim {ClaimId} was changed by another request", claim.Id);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Could not record billing claim {ClaimId}: {Reason}", claim.Id, ex.Message);
        }
    }

    private async Task ReleaseAsync(BillingClaim claim)
    {
        try
        {
            await _claims.TryReleaseAsync(claim, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Could not release billing claim {ClaimId}: {Reason}", claim.Id, ex.Message);
        }
    }
}
