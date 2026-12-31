using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

internal enum ClaimedWriteOutcome
{
    Created,
    AlreadyExists,
    Processing
}

internal sealed record ClaimedWriteResult<T>(ClaimedWriteOutcome Outcome, T? Value) where T : class;

/// <summary>
/// Runs a provider write at most once per reference: claim, call, record. A caller that finds the claim taken
/// waits for the holder's outcome instead of calling the provider.
/// </summary>
internal sealed class ClaimedWriter
{
    /// <summary>
    /// How long an unsettled claim blocks a new attempt. Far longer than a write can take, so that a record
    /// Maxio did create has become visible to a lookup by then.
    /// </summary>
    internal static readonly TimeSpan AbandonedAfter = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan SettleTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan WaitForHolder = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);
    private const int MaxRounds = 3;

    private readonly IBillingClaimStore _claims;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ClaimedWriter> _logger;

    public ClaimedWriter(IBillingClaimStore claims, TimeProvider timeProvider, ILogger<ClaimedWriter> logger)
    {
        _claims = claims;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <param name="find">Looks the record up by its reference; null only when it does not exist.</param>
    /// <param name="create">Performs the write, sending that same reference.</param>
    public async Task<ClaimedWriteResult<T>> RunAsync<T>(
        BillingClaimKind kind,
        string ownerReference,
        string reference,
        string? planHandle,
        Func<CancellationToken, Task<T?>> find,
        Func<Task<T>> create,
        CancellationToken cancellationToken) where T : class
    {
        var id = ClaimId(kind, reference);

        for (var round = 0; round < MaxRounds; round++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var claim = new BillingClaim(id, kind, ownerReference, reference, planHandle, _timeProvider.GetUtcNow());
            if (await _claims.TryAcquireAsync(claim))
            {
                return await WriteAsync(claim, find, create);
            }

            var held = await WaitForHolderAsync(id, cancellationToken);
            if (held is null)
            {
                continue; // The holder's write was refused and the claim released.
            }

            var found = await find(cancellationToken);
            if (found is not null)
            {
                if (held.Status != BillingClaimStatus.Completed)
                {
                    await _claims.TrySetStatusAsync(held, BillingClaimStatus.Completed);
                }
                return new ClaimedWriteResult<T>(ClaimedWriteOutcome.AlreadyExists, found);
            }

            // Not there, but possibly just not visible yet. Only an old claim is evidence of a write that never landed.
            if (!IsAbandoned(held, _timeProvider.GetUtcNow()))
            {
                return new ClaimedWriteResult<T>(ClaimedWriteOutcome.Processing, null);
            }

            if (await _claims.TrySetStatusAsync(held, BillingClaimStatus.InFlight))
            {
                _logger.LogWarning("Took over abandoned billing claim {ClaimId}.", id);
                return await WriteAsync(held, find, create);
            }
        }

        return new ClaimedWriteResult<T>(ClaimedWriteOutcome.Processing, null);
    }

    internal static bool IsAbandoned(BillingClaim claim, DateTimeOffset now) => now - claim.UpdatedAt >= AbandonedAfter;

    private async Task<ClaimedWriteResult<T>> WriteAsync<T>(BillingClaim claim, Func<CancellationToken, Task<T?>> find, Func<Task<T>> create) where T : class
    {
        try
        {
            var created = await create();
            await RecordAsync(claim, BillingClaimStatus.Completed);
            return new ClaimedWriteResult<T>(ClaimedWriteOutcome.Created, created);
        }
        catch (WriteOutcomeUnknownException)
        {
            var found = await TryFindAsync(claim, find);
            await RecordAsync(claim, found is null ? BillingClaimStatus.Unknown : BillingClaimStatus.Completed);
            return new ClaimedWriteResult<T>(found is null ? ClaimedWriteOutcome.Processing : ClaimedWriteOutcome.Created, found);
        }
        catch (BillingProviderException ex)
        {
            // "Rejected" can also mean that our reference is taken, by an attempt whose claim was lost.
            var found = ex.Failure == BillingFailure.Rejected ? await TryFindAsync(claim, find) : null;
            if (found is not null)
            {
                await RecordAsync(claim, BillingClaimStatus.Completed);
                return new ClaimedWriteResult<T>(ClaimedWriteOutcome.AlreadyExists, found);
            }

            await ReleaseAsync(claim);
            throw;
        }
    }

    /// <summary>Waits while the holder is still calling the provider. Returns null when the claim is gone.</summary>
    private async Task<BillingClaim?> WaitForHolderAsync(string id, CancellationToken cancellationToken)
    {
        var waitingSince = _timeProvider.GetTimestamp();
        while (true)
        {
            var claim = await _claims.FindAsync(id, cancellationToken);
            if (claim is null
                || claim.Status != BillingClaimStatus.InFlight
                || IsAbandoned(claim, _timeProvider.GetUtcNow())
                || _timeProvider.GetElapsedTime(waitingSince) >= WaitForHolder)
            {
                return claim;
            }
            await Task.Delay(PollInterval, _timeProvider, cancellationToken);
        }
    }

    private async Task<T?> TryFindAsync<T>(BillingClaim claim, Func<CancellationToken, Task<T?>> find) where T : class
    {
        using var timeout = new CancellationTokenSource(SettleTimeout, _timeProvider);
        try
        {
            return await find(timeout.Token);
        }
        catch (Exception ex) when (ex is BillingProviderException or OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not look up the outcome of billing claim {ClaimId}.", claim.Id);
            return null;
        }
    }

    /// <summary>
    /// By now the provider has answered, so failing to note it down must not turn into a failed request. The
    /// claim stays open and is settled by a lookup later.
    /// </summary>
    private async Task RecordAsync(BillingClaim claim, BillingClaimStatus status)
    {
        try
        {
            await _claims.TrySetStatusAsync(claim, status);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not record status {Status} on billing claim {ClaimId}.", status, claim.Id);
        }
    }

    private async Task ReleaseAsync(BillingClaim claim)
    {
        try
        {
            await _claims.TryReleaseAsync(claim);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not release billing claim {ClaimId}; it expires by itself.", claim.Id);
        }
    }

    /// <summary>Hashed: fits any key length, is safe to log and ignores the collation of the database.</summary>
    private static string ClaimId(BillingClaimKind kind, string reference) =>
        $"{kind.ToString().ToLowerInvariant()}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(reference))).ToLowerInvariant()}";
}
