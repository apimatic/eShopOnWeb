using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Claims on studio writes, kept in the catalog database. A claim is an insert with a primary key derived from what
/// the request is for, made before the provider is called: the store refuses the second one, and the second caller
/// then waits for the first to settle and gets its result.
/// </summary>
public class StudioClaimStore
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan WaitBudget = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    private readonly CatalogContext _db;

    public StudioClaimStore(CatalogContext db)
    {
        _db = db;
    }

    /// <summary>The store refused an insert or update: a duplicate key (SQL Server, or the in-memory store) or a lost race.</summary>
    private static bool IsKeyRefusal(Exception ex) =>
        ex is DbUpdateException || (ex is ArgumentException && ex.Message.Contains("same key", StringComparison.Ordinal));

    public static string IdentityKey(string userName) => userName.Trim().ToLowerInvariant();

    // ---- client links -------------------------------------------------------------------------------------

    public Task<StudioClientLink?> FindLinkAsync(string identityKey, CancellationToken ct) =>
        _db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.IdentityKey == identityKey, ct);

    /// <summary>Inserts the link in the Creating state. False when the store refused it because the shopper already has one.</summary>
    public async Task<StudioClientLink?> TryClaimLinkAsync(string identityKey, int homeLocationId, CancellationToken ct)
    {
        var link = new StudioClientLink
        {
            IdentityKey = identityKey,
            Status = StudioClientLink.CreatingStatus,
            HomeLocationId = homeLocationId,
            CreatedUtc = DateTime.UtcNow,
        };
        _db.StudioClientLinks.Add(link);
        try
        {
            await _db.SaveChangesAsync(ct);
            return link;
        }
        catch (Exception ex) when (IsKeyRefusal(ex))
        {
            _db.Entry(link).State = EntityState.Detached;
            return null;
        }
    }

    /// <summary>Takes over a link whose creator died before settling it. Only one taker wins.</summary>
    public async Task<StudioClientLink?> TryTakeOverStaleLinkAsync(string identityKey, CancellationToken ct)
    {
        var link = await _db.StudioClientLinks.FirstOrDefaultAsync(l => l.IdentityKey == identityKey, ct);
        if (link is null || link.Status != StudioClientLink.CreatingStatus || DateTime.UtcNow - link.CreatedUtc < StaleAfter)
        {
            return null;
        }

        link.CreatedUtc = DateTime.UtcNow;
        try
        {
            await _db.SaveChangesAsync(ct);
            return link;
        }
        catch (Exception ex) when (IsKeyRefusal(ex))
        {
            _db.Entry(link).State = EntityState.Detached;
            return null;
        }
    }

    public async Task ActivateLinkAsync(StudioClientLink link, string clientId, long? uniqueId, CancellationToken ct)
    {
        link.MindbodyClientId = clientId;
        link.MindbodyUniqueId = uniqueId;
        link.Status = StudioClientLink.ActiveStatus;
        await _db.SaveChangesAsync(ct);
    }

    public async Task ReleaseLinkAsync(StudioClientLink link)
    {
        _db.StudioClientLinks.Remove(link);
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
        }
    }

    public async Task<StudioClientLink> WaitForLinkAsync(string identityKey, CancellationToken ct)
    {
        var until = DateTime.UtcNow + WaitBudget;
        while (DateTime.UtcNow < until)
        {
            var link = await FindLinkAsync(identityKey, ct);
            if (link is null || link.Status == StudioClientLink.ActiveStatus)
            {
                return link!;
            }

            await Task.Delay(PollInterval, ct);
        }

        throw new StudioException(409, "Your studio profile is still being set up; try again shortly.", "studio_client_in_progress");
    }

    // ---- booking claims -----------------------------------------------------------------------------------

    public Task<StudioBookingClaim?> FindOwnedAsync(string kind, string bookingId, string ownerKey, CancellationToken ct) =>
        _db.StudioBookingClaims.FirstOrDefaultAsync(
            c => c.Kind == kind && c.ProviderBookingId == bookingId && c.OwnerKey == ownerKey, ct);

    /// <summary>
    /// Claims the write described by <paramref name="proto"/>. Returns the claim and whether this caller owns it;
    /// a caller that does not own it gets the settled claim of the first one.
    /// </summary>
    public async Task<(StudioBookingClaim Claim, bool Owner)> ClaimAsync(StudioBookingClaim proto, CancellationToken ct)
    {
        var until = DateTime.UtcNow + WaitBudget;
        while (true)
        {
            var entity = Copy(proto);
            _db.StudioBookingClaims.Add(entity);
            try
            {
                await _db.SaveChangesAsync(ct);
                return (entity, true);
            }
            catch (Exception ex) when (IsKeyRefusal(ex))
            {
                _db.Entry(entity).State = EntityState.Detached;
            }

            var existing = await _db.StudioBookingClaims.FirstOrDefaultAsync(c => c.ClaimKey == proto.ClaimKey, ct);
            if (existing is null)
            {
                continue; // the first caller's claim was released: take it
            }

            var stale = existing.Status == StudioBookingClaim.PendingStatus && DateTime.UtcNow - existing.ClaimedUtc > StaleAfter;
            if (existing.Status == StudioBookingClaim.CancelledStatus || stale)
            {
                // A cancelled booking can be booked again, a dead holder's claim is taken over: one taker wins.
                Overwrite(existing, proto);
                try
                {
                    await _db.SaveChangesAsync(ct);
                    return (existing, true);
                }
                catch (Exception ex) when (IsKeyRefusal(ex))
                {
                    _db.Entry(existing).State = EntityState.Detached;
                    continue;
                }
            }

            if (existing.Status == StudioBookingClaim.DoneStatus)
            {
                _db.Entry(existing).State = EntityState.Detached;
                return (existing, false);
            }

            _db.Entry(existing).State = EntityState.Detached;
            if (DateTime.UtcNow >= until)
            {
                throw new StudioException(409, "This request is already being processed; try again shortly.", "studio_in_progress");
            }

            await Task.Delay(PollInterval, ct);
        }
    }

    public async Task CompleteAsync(StudioBookingClaim claim, string? providerBookingId, CancellationToken ct)
    {
        claim.Status = StudioBookingClaim.DoneStatus;
        claim.ProviderBookingId = providerBookingId ?? claim.ProviderBookingId;
        await _db.SaveChangesAsync(ct);
    }

    public async Task MarkCancelledAsync(StudioBookingClaim booking, CancellationToken ct)
    {
        booking.Status = StudioBookingClaim.CancelledStatus;
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.Entry(booking).State = EntityState.Detached; // someone else already settled it
        }
    }

    public async Task ReleaseAsync(StudioBookingClaim claim)
    {
        _db.StudioBookingClaims.Remove(claim);
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
        }
    }

    private static StudioBookingClaim Copy(StudioBookingClaim p) => new()
    {
        ClaimKey = p.ClaimKey,
        Kind = p.Kind,
        OwnerKey = p.OwnerKey,
        ProviderClientId = p.ProviderClientId,
        Status = StudioBookingClaim.PendingStatus,
        ProviderBookingId = p.ProviderBookingId,
        ClassId = p.ClassId,
        StartUtc = p.StartUtc,
        EndUtc = p.EndUtc,
        ClaimedUtc = DateTime.UtcNow,
    };

    private static void Overwrite(StudioBookingClaim target, StudioBookingClaim p)
    {
        target.Kind = p.Kind;
        target.OwnerKey = p.OwnerKey;
        target.ProviderClientId = p.ProviderClientId;
        target.Status = StudioBookingClaim.PendingStatus;
        target.ProviderBookingId = p.ProviderBookingId;
        target.ClassId = p.ClassId;
        target.StartUtc = p.StartUtc;
        target.EndUtc = p.EndUtc;
        target.ClaimedUtc = DateTime.UtcNow;
    }
}
