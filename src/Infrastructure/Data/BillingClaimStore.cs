using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// EF Core implementation of <see cref="IBillingClaimStore"/> over <see cref="CatalogContext"/>.
/// Duplicate claims are refused by the primary key (enforced by SQL Server and by the in-memory provider);
/// take-overs are refused by the <see cref="BillingClaim.ConcurrencyStamp"/> concurrency token.
/// </summary>
public class BillingClaimStore : IBillingClaimStore
{
    private readonly CatalogContext _db;

    public BillingClaimStore(CatalogContext db)
    {
        _db = db;
    }

    public async Task<BillingCustomerClaim?> GetCustomerClaimAsync(string userId, CancellationToken cancellationToken = default)
    {
        var claim = await _db.BillingCustomerClaims.AsNoTracking()
            .SingleOrDefaultAsync(c => c.UserId == userId, cancellationToken);
        return Track(claim);
    }

    public async Task<SubscriptionClaim?> GetSubscriptionClaimAsync(string userId, string planHandle, CancellationToken cancellationToken = default)
    {
        var claim = await _db.SubscriptionClaims.AsNoTracking()
            .SingleOrDefaultAsync(c => c.UserId == userId && c.PlanHandle == planHandle, cancellationToken);
        return Track(claim);
    }

    public async Task<IReadOnlyList<SubscriptionClaim>> ListSubscriptionClaimsAsync(string userId, CancellationToken cancellationToken = default)
    {
        var claims = await _db.SubscriptionClaims.AsNoTracking()
            .Where(c => c.UserId == userId)
            .ToListAsync(cancellationToken);
        return claims.Select(c => Track(c)!).ToList();
    }

    public async Task<bool> TryInsertAsync(BillingClaim claim, CancellationToken cancellationToken = default)
    {
        Detach(claim);
        var entry = _db.Add(claim);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            // SQL Server raises DbUpdateException on a primary-key violation; the in-memory provider raises
            // ArgumentException ("An item with the same key has already been added"). Either way, the refusal is
            // only a duplicate if the key now exists — anything else is a real failure and propagates.
            entry.State = EntityState.Detached;
            if (await ExistsAsync(claim, cancellationToken))
            {
                return false;
            }
            throw;
        }
    }

    public async Task<bool> TryUpdateAsync(BillingClaim claim, CancellationToken cancellationToken = default)
    {
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    public async Task<bool> TryRemoveAsync(BillingClaim claim, CancellationToken cancellationToken = default)
    {
        _db.Remove(claim);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            _db.Entry(claim).State = EntityState.Detached;
            return false;
        }
    }

    private Task<bool> ExistsAsync(BillingClaim claim, CancellationToken cancellationToken) => claim switch
    {
        BillingCustomerClaim c => _db.BillingCustomerClaims.AsNoTracking().AnyAsync(x => x.UserId == c.UserId, cancellationToken),
        SubscriptionClaim s => _db.SubscriptionClaims.AsNoTracking().AnyAsync(x => x.UserId == s.UserId && x.PlanHandle == s.PlanHandle, cancellationToken),
        _ => throw new ArgumentOutOfRangeException(nameof(claim), claim.GetType().Name, "Unsupported claim type."),
    };

    /// <summary>
    /// Attach a freshly read row so later changes are saved against the concurrency stamp that was read,
    /// replacing any stale instance of the same row this context may still be tracking.
    /// </summary>
    private T? Track<T>(T? claim) where T : BillingClaim
    {
        if (claim is null)
        {
            return null;
        }
        Detach(claim);
        _db.Attach(claim);
        return claim;
    }

    private void Detach(BillingClaim claim)
    {
        var stale = _db.ChangeTracker.Entries<BillingClaim>()
            .Where(e => e.Entity.GetType() == claim.GetType() && SameKey(e.Entity, claim))
            .ToList();
        foreach (var entry in stale)
        {
            entry.State = EntityState.Detached;
        }
    }

    private static bool SameKey(BillingClaim a, BillingClaim b) => (a, b) switch
    {
        (SubscriptionClaim x, SubscriptionClaim y) => x.UserId == y.UserId && x.PlanHandle == y.PlanHandle,
        _ => a.UserId == b.UserId,
    };
}
