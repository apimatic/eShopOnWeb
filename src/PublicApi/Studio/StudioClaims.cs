using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>What a studio write produced: the Mindbody reference and the result to replay to a repeated request.</summary>
public record WriteOutcome(string? Reference, string? ResultJson = null, int? ClassId = null);

/// <summary>
/// Claim -> Mindbody call -> record the result, for every studio write.
/// The claim is a row of its own inserted before the call: the (Kind, Key) primary key refuses a second caller,
/// so a request the mobile app sends again never reaches Mindbody twice. A repeat of a finished request is
/// answered with the stored result; a repeat of one still in flight is refused with 409.
/// </summary>
public class StudioClaims
{
    /// <summary>A pending claim older than this is treated as abandoned and settled against Mindbody.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(90);

    private readonly CatalogContext _db;
    private readonly ILogger<StudioClaims> _logger;

    public StudioClaims(CatalogContext db, ILogger<StudioClaims> logger)
    {
        _db = db;
        _logger = logger;
    }

    public static string Normalize(string userName) => userName.Trim().ToUpperInvariant();

    public Task<StudioClaim?> FindAsync(string kind, string key, CancellationToken ct) =>
        _db.StudioClaims.FirstOrDefaultAsync(c => c.Kind == kind && c.Key == key, ct);

    /// <summary>The confirmed claim of this kind owned by <paramref name="user"/> with this Mindbody reference.</summary>
    public Task<StudioClaim?> FindOwnAsync(string kind, string user, string reference, CancellationToken ct) =>
        _db.StudioClaims.FirstOrDefaultAsync(
            c => c.Kind == kind && c.UserName == user && c.Reference == reference && c.State == StudioClaim.StateConfirmed, ct);

    /// <summary>
    /// Runs one write under a claim. <paramref name="reconcile"/> re-reads Mindbody and returns the outcome when the
    /// write is there, <c>null</c> when it verifiably is not, and throws when it cannot tell.
    /// <paramref name="removeOnConfirm"/> is deleted in the same save that confirms the claim.
    /// </summary>
    public async Task<(StudioClaim Claim, bool Replayed)> RunAsync(
        string kind, string key, string user,
        Func<CancellationToken, Task<WriteOutcome>> write,
        Func<CancellationToken, Task<WriteOutcome?>> reconcile,
        CancellationToken ct,
        StudioClaim? removeOnConfirm = null)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var existing = await FindAsync(kind, key, ct);
            StudioClaim claim;

            if (existing is not null)
            {
                if (existing.State == StudioClaim.StateConfirmed) return (existing, true);

                if (!existing.Unknown && DateTime.UtcNow - existing.CreatedUtc < StaleAfter)
                {
                    // The same request is in flight (the app sent it again): wait for it and answer with its result.
                    var other = await WaitForOtherAsync(kind, key, ct);
                    if (other is { State: StudioClaim.StateConfirmed }) return (other, true);
                    _db.Entry(existing).State = EntityState.Detached;
                    if (other is null) continue; // it was released (the studio refused it): look again
                    throw StudioException.Conflict("This request is already being processed. Try again in a moment.", retryable: true);
                }

                // Abandoned: settle against Mindbody before deciding.
                var found = await SettleAsync(reconcile);
                if (found is not null)
                {
                    await ConfirmAsync(existing, found, removeOnConfirm);
                    return (existing, true);
                }

                existing.CreatedUtc = DateTime.UtcNow;
                existing.Version++;
                existing.Unknown = false;
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (DbUpdateException)
                {
                    _db.Entry(existing).State = EntityState.Detached;
                    throw StudioException.Conflict("This request is already being processed. Try again in a moment.", retryable: true);
                }
                claim = existing;
            }
            else
            {
                claim = new StudioClaim
                {
                    Kind = kind,
                    Key = key,
                    UserName = user,
                    State = StudioClaim.StatePending,
                    CreatedUtc = DateTime.UtcNow,
                };
                _db.StudioClaims.Add(claim);
                try
                {
                    await _db.SaveChangesAsync(ct);
                }
                catch (DbUpdateException)
                {
                    // Someone else claimed it first: look again and answer from their claim.
                    _db.Entry(claim).State = EntityState.Detached;
                    continue;
                }
            }

            return await PerformAsync(claim, write, reconcile, ct, removeOnConfirm);
        }

        throw StudioException.Conflict("This request is already being processed. Try again in a moment.", retryable: true);
    }

    private async Task<StudioClaim?> WaitForOtherAsync(string kind, string key, CancellationToken ct)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(12);
        StudioClaim? current = null;
        while (DateTime.UtcNow < until)
        {
            await Task.Delay(250, ct);
            current = await _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(x => x.Kind == kind && x.Key == key, ct);
            if (current is null || current.State == StudioClaim.StateConfirmed || current.Unknown) return current;
        }
        return current;
    }

    private async Task<(StudioClaim, bool)> PerformAsync(
        StudioClaim claim,
        Func<CancellationToken, Task<WriteOutcome>> write,
        Func<CancellationToken, Task<WriteOutcome?>> reconcile,
        CancellationToken ct, StudioClaim? removeOnConfirm)
    {
        WriteOutcome outcome;
        try
        {
            outcome = await write(ct);
        }
        catch (StudioException)
        {
            await ReleaseAsync(claim);
            throw;
        }
        catch (Exception ex) when (ex is StudioUnknownOutcomeException or OperationCanceledException)
        {
            // The connection failed, or the budget ran out, after the write may have been carried out.
            // Settle it here, before answering: re-read Mindbody for the booking.
            WriteOutcome? found;
            try
            {
                found = await SettleAsync(reconcile);
            }
            catch (Exception settleEx)
            {
                claim.Unknown = true;
                try { await _db.SaveChangesAsync(CancellationToken.None); } catch (DbUpdateException) { /* stays pending; swept on the next request */ }
                _logger.LogError(settleEx, "Studio write {Kind} {Key} has an unknown outcome", claim.Kind, claim.Key);
                throw StudioException.Unavailable("The studio did not confirm the request. Try again in a moment.", ex);
            }

            if (found is null)
            {
                await ReleaseAsync(claim);
                throw StudioException.Unavailable("The studio did not carry out the request. Try again.", ex);
            }

            _logger.LogWarning("Studio write {Kind} {Key} was settled after a failed connection", claim.Kind, claim.Key);
            await ConfirmAsync(claim, found, removeOnConfirm);
            return (claim, false);
        }

        await ConfirmAsync(claim, outcome, removeOnConfirm);
        return (claim, false);
    }

    private static async Task<WriteOutcome?> SettleAsync(Func<CancellationToken, Task<WriteOutcome?>> reconcile)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await reconcile(cts.Token);
    }

    private async Task ConfirmAsync(StudioClaim claim, WriteOutcome outcome, StudioClaim? removeOnConfirm)
    {
        claim.State = StudioClaim.StateConfirmed;
        claim.Reference = outcome.Reference;
        claim.ResultJson = outcome.ResultJson;
        claim.ClassId = outcome.ClassId ?? claim.ClassId;
        claim.Unknown = false;
        if (removeOnConfirm is not null) _db.StudioClaims.Remove(removeOnConfirm);
        await _db.SaveChangesAsync(CancellationToken.None);
    }

    private async Task ReleaseAsync(StudioClaim claim)
    {
        try
        {
            _db.StudioClaims.Remove(claim);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex)
        {
            _db.Entry(claim).State = EntityState.Detached;
            _logger.LogWarning(ex, "Could not release studio claim {Kind} {Key}; it expires on its own", claim.Kind, claim.Key);
        }
    }
}
