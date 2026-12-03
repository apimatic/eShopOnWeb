using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public enum AcquireOutcome
{
    /// <summary>This caller owns the claim and must make the write.</summary>
    Won,

    /// <summary>This caller owns the claim, but a previous owner may have written: re-read the studio before writing.</summary>
    WonAfterUnknown,

    /// <summary>Another caller already completed this: answer with the claim's result.</summary>
    Settled,
}

public sealed record Acquisition(AcquireOutcome Outcome, StudioClaim Claim);

/// <summary>
/// Claims for studio writes. The claim is a row of its own taken BEFORE the studio is called; the primary key refuses a
/// second concurrent claim, and every other change (take over, cancel) is a compare-and-set on <c>Version</c>.
/// The second caller waits for the first one's claim to settle and answers with its result.
/// </summary>
public class StudioClaimStore
{
    public static readonly TimeSpan Lease = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(250);

    private readonly CatalogContext _db;
    private readonly ILogger<StudioClaimStore> _logger;

    public StudioClaimStore(CatalogContext db, ILogger<StudioClaimStore> logger)
    {
        _db = db;
        _logger = logger;
    }

    public async Task<StudioClaim?> FindAsync(string key, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        return await _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
    }

    public async Task<StudioClaim?> FindByPublicIdAsync(string publicId, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        return await _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.PublicId == publicId, ct);
    }

    /// <summary>Takes the claim for a write, waiting (until <paramref name="deadline"/>) for a claim another caller holds.</summary>
    public async Task<Acquisition> AcquireAsync(string key, string kind, string owner, Action<StudioClaim> init, DateTimeOffset deadline, CancellationToken ct)
    {
        while (true)
        {
            _db.ChangeTracker.Clear();
            var row = await _db.StudioClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);

            if (row is null)
            {
                var claim = new StudioClaim
                {
                    Key = key, Kind = kind, OwnerUserKey = owner, State = StudioClaimState.Pending,
                    LeaseUntilUtc = DateTimeOffset.UtcNow + Lease,
                };
                init(claim);
                try
                {
                    _db.StudioClaims.Add(claim);
                    await _db.SaveChangesAsync(ct);
                    _db.ChangeTracker.Clear();
                    return new Acquisition(AcquireOutcome.Won, claim);
                }
                catch (Exception ex) when (ex is DbUpdateException or ArgumentException or InvalidOperationException)
                {
                    // The primary key refused (a relational store raises DbUpdateException, the in-memory one an ArgumentException):
                    // someone else claimed it first. Re-read and wait for their result; if no claim exists the failure was something else.
                    _db.ChangeTracker.Clear();
                    if (!await _db.StudioClaims.AsNoTracking().AnyAsync(c => c.Key == key, ct)) throw;
                    continue;
                }
            }

            switch (row.State)
            {
                case StudioClaimState.Done:
                    return new Acquisition(AcquireOutcome.Settled, row);

                case StudioClaimState.Released:
                case StudioClaimState.Cancelled:
                {
                    // The earlier attempt was refused (or the booking was cancelled): this caller starts a fresh one.
                    var taken = await TransitionAsync(row.Key, row.Version, c =>
                    {
                        c.State = StudioClaimState.Pending;
                        c.PublicId = Guid.NewGuid().ToString("N");
                        c.LeaseUntilUtc = DateTimeOffset.UtcNow + Lease;
                        c.MindbodyVisitId = null;
                        c.MindbodyAppointmentId = null;
                        init(c);
                    }, ct);
                    if (taken is not null) return new Acquisition(AcquireOutcome.Won, taken);
                    break;
                }

                case StudioClaimState.Unknown:
                {
                    var taken = await TransitionAsync(row.Key, row.Version, c =>
                    {
                        c.State = StudioClaimState.Pending;
                        c.LeaseUntilUtc = DateTimeOffset.UtcNow + Lease;
                    }, ct);
                    if (taken is not null) return new Acquisition(AcquireOutcome.WonAfterUnknown, taken);
                    break;
                }

                default: // Pending, Cancelling
                    if (row.LeaseUntilUtc < DateTimeOffset.UtcNow)
                    {
                        // The holder died or never settled: this caller takes over and reconciles first.
                        var taken = await TransitionAsync(row.Key, row.Version, c =>
                        {
                            c.State = StudioClaimState.Pending;
                            c.LeaseUntilUtc = DateTimeOffset.UtcNow + Lease;
                        }, ct);
                        if (taken is not null) return new Acquisition(AcquireOutcome.WonAfterUnknown, taken);
                    }

                    break;
            }

            await WaitAsync(deadline, "The same request is still being processed.", ct);
        }
    }

    /// <summary>Claims the cancellation of one of the owner's bookings (Done -> Cancelling).</summary>
    public async Task<Acquisition> AcquireCancelAsync(string publicId, string owner, string kind, DateTimeOffset deadline, CancellationToken ct)
    {
        while (true)
        {
            var row = await FindByPublicIdAsync(publicId, ct);
            if (row is null || !string.Equals(row.OwnerUserKey, owner, StringComparison.Ordinal) || row.Kind != kind)
            {
                throw StudioException.NotFound("No such booking.");
            }

            switch (row.State)
            {
                case StudioClaimState.Cancelled:
                    return new Acquisition(AcquireOutcome.Settled, row);

                case StudioClaimState.Released:
                    throw StudioException.NotFound("No such booking.");

                case StudioClaimState.Unknown:
                    throw StudioException.Conflict("The booking is still being confirmed with the studio; try again shortly.");

                case StudioClaimState.Done:
                {
                    var taken = await TransitionAsync(row.Key, row.Version, c =>
                    {
                        c.State = StudioClaimState.Cancelling;
                        c.LeaseUntilUtc = DateTimeOffset.UtcNow + Lease;
                    }, ct);
                    if (taken is not null) return new Acquisition(AcquireOutcome.Won, taken);
                    break;
                }

                default: // Pending (booking in flight) or Cancelling (a cancel in flight)
                    if (row.State == StudioClaimState.Cancelling && row.LeaseUntilUtc < DateTimeOffset.UtcNow)
                    {
                        var taken = await TransitionAsync(row.Key, row.Version, c => c.LeaseUntilUtc = DateTimeOffset.UtcNow + Lease, ct);
                        if (taken is not null) return new Acquisition(AcquireOutcome.WonAfterUnknown, taken);
                    }

                    break;
            }

            await WaitAsync(deadline, "The booking is still being processed.", ct);
        }
    }

    /// <summary>Records the outcome on a claim this caller owns. Never cancelled: the result must be written even if the request was.</summary>
    public async Task SettleAsync(StudioClaim claim, string state, Action<StudioClaim>? mutate = null)
    {
        var settled = await TransitionAsync(claim.Key, claim.Version, c =>
        {
            c.State = state;
            c.LeaseUntilUtc = DateTimeOffset.UtcNow;
            mutate?.Invoke(c);
        }, CancellationToken.None);

        if (settled is null)
        {
            _logger.LogWarning("Studio claim {Key} was taken over before its owner could record {State}", claim.Key, state);
        }
        else
        {
            claim.Version = settled.Version;
            claim.State = settled.State;
            mutate?.Invoke(claim);
        }
    }

    private async Task<StudioClaim?> TransitionAsync(string key, int expectedVersion, Action<StudioClaim> change, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var row = await _db.StudioClaims.FirstOrDefaultAsync(c => c.Key == key, ct);
        if (row is null || row.Version != expectedVersion)
        {
            _db.ChangeTracker.Clear();
            return null;
        }

        change(row);
        row.Version = expectedVersion + 1; // the concurrency token: a racing transition fails its SaveChanges
        try
        {
            await _db.SaveChangesAsync(ct);
            var saved = row;
            _db.ChangeTracker.Clear();
            return saved;
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.ChangeTracker.Clear();
            return null;
        }
    }

    private static async Task WaitAsync(DateTimeOffset deadline, string inProgress, CancellationToken ct)
    {
        if (DateTimeOffset.UtcNow + Poll >= deadline)
        {
            // Not failed, still in progress.
            throw StudioException.Conflict(inProgress + " Try again shortly.");
        }

        await Task.Delay(Poll, ct);
    }
}
