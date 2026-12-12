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
/// EF Core implementation of <see cref="IBillingClaimStore"/> on <see cref="CatalogContext"/>.
/// Claims are refused by the primary key, which SQL Server and the EF in-memory provider both enforce.
/// </summary>
public class BillingClaimStore : IBillingClaimStore
{
    private readonly CatalogContext _db;

    public BillingClaimStore(CatalogContext db)
    {
        _db = db;
    }

    public Task<bool> TryInsertCustomerLinkAsync(BillingCustomerLink link, CancellationToken cancellationToken = default) =>
        TryInsertAsync(link, () => _db.BillingCustomerLinks.AsNoTracking()
            .AnyAsync(l => l.CustomerReference == link.CustomerReference, CancellationToken.None), cancellationToken);

    public Task<BillingCustomerLink?> GetCustomerLinkAsync(string customerReference, CancellationToken cancellationToken = default) =>
        _db.BillingCustomerLinks.AsNoTracking()
            .FirstOrDefaultAsync(l => l.CustomerReference == customerReference, cancellationToken);

    public Task UpdateCustomerLinkAsync(BillingCustomerLink link, CancellationToken cancellationToken = default) =>
        UpdateAsync(link, cancellationToken);

    public Task DeleteCustomerLinkAsync(string customerReference, CancellationToken cancellationToken = default) =>
        DeleteAsync<BillingCustomerLink>(customerReference, cancellationToken);

    public Task<bool> TryInsertSubscriptionClaimAsync(SubscriptionClaim claim, CancellationToken cancellationToken = default) =>
        TryInsertAsync(claim, () => _db.SubscriptionClaims.AsNoTracking()
            .AnyAsync(c => c.ClaimKey == claim.ClaimKey, CancellationToken.None), cancellationToken);

    public Task<SubscriptionClaim?> GetSubscriptionClaimAsync(string claimKey, CancellationToken cancellationToken = default) =>
        _db.SubscriptionClaims.AsNoTracking()
            .FirstOrDefaultAsync(c => c.ClaimKey == claimKey, cancellationToken);

    public Task UpdateSubscriptionClaimAsync(SubscriptionClaim claim, CancellationToken cancellationToken = default) =>
        UpdateAsync(claim, cancellationToken);

    public Task DeleteSubscriptionClaimAsync(string claimKey, CancellationToken cancellationToken = default) =>
        DeleteAsync<SubscriptionClaim>(claimKey, cancellationToken);

    public async Task<IReadOnlyList<SubscriptionClaim>> ListUnsettledSubscriptionClaimsAsync(DateTimeOffset pendingOlderThan, CancellationToken cancellationToken = default)
    {
        var rows = await _db.SubscriptionClaims.AsNoTracking()
            .Where(c => c.Status != BillingClaimStatus.Created)
            .ToListAsync(cancellationToken);
        // Filtered in memory: DateTimeOffset comparisons are not translatable on every provider.
        return rows.Where(c => c.Status == BillingClaimStatus.Unknown || c.UpdatedAt < pendingOlderThan).ToList();
    }

    public async Task<IReadOnlyList<BillingCustomerLink>> ListUnsettledCustomerLinksAsync(DateTimeOffset pendingOlderThan, CancellationToken cancellationToken = default)
    {
        var rows = await _db.BillingCustomerLinks.AsNoTracking()
            .Where(l => l.Status != BillingClaimStatus.Created)
            .ToListAsync(cancellationToken);
        return rows.Where(l => l.Status == BillingClaimStatus.Unknown || l.UpdatedAt < pendingOlderThan).ToList();
    }

    private async Task<bool> TryInsertAsync<T>(T entity, Func<Task<bool>> existsAsync, CancellationToken cancellationToken)
        where T : class
    {
        // Fast path for the common "already claimed" case (avoids a provider error log). This read is NOT
        // the guard: two racing callers can both pass it, and the primary-key insert below refuses the second.
        if (await existsAsync())
        {
            return false;
        }

        DetachTrackedWithSameKey(entity);
        _db.Set<T>().Add(entity);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            // The relational provider raises DbUpdateException on a duplicate primary key; the in-memory
            // provider raises its own exception type. Only a row that now exists makes this a refused
            // claim — anything else is a real store failure and is rethrown.
            _db.Entry(entity).State = EntityState.Detached;
            if (await existsAsync())
            {
                return false;
            }
            throw;
        }
        finally
        {
            _db.Entry(entity).State = EntityState.Detached;
        }
    }

    private async Task UpdateAsync<T>(T entity, CancellationToken cancellationToken) where T : class
    {
        DetachTrackedWithSameKey(entity);
        _db.Set<T>().Update(entity);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            _db.Entry(entity).State = EntityState.Detached;
        }
    }

    private async Task DeleteAsync<T>(string key, CancellationToken cancellationToken) where T : class
    {
        var tracked = await _db.Set<T>().FindAsync(new object[] { key }, cancellationToken);
        if (tracked is null)
        {
            return;
        }
        _db.Set<T>().Remove(tracked);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            _db.Entry(tracked).State = EntityState.Detached;
        }
    }

    private void DetachTrackedWithSameKey<T>(T entity) where T : class
    {
        var key = _db.Model.FindEntityType(typeof(T))!.FindPrimaryKey()!;
        var entityEntry = _db.Entry(entity);
        var keyValues = key.Properties.Select(p => entityEntry.Property(p.Name).CurrentValue).ToArray();
        foreach (var entry in _db.ChangeTracker.Entries<T>().ToList())
        {
            if (ReferenceEquals(entry.Entity, entity))
            {
                continue;
            }
            var entryKey = key.Properties.Select(p => entry.Property(p.Name).CurrentValue).ToArray();
            if (entryKey.SequenceEqual(keyValues))
            {
                entry.State = EntityState.Detached;
            }
        }
    }
}
