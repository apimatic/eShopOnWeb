using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>
/// <see cref="ISubscriptionClaimStore"/> on the application's <see cref="CatalogContext"/>. A second claim for the
/// same key is refused by the table's primary key (SQL Server and the EF in-memory provider both enforce it);
/// take-overs are guarded by an optimistic-concurrency token.
/// </summary>
public class EfSubscriptionClaimStore : ISubscriptionClaimStore
{
    private readonly CatalogContext _db;

    public EfSubscriptionClaimStore(CatalogContext db)
    {
        _db = db;
    }

    public async Task<bool> TryAddAsync(BillingClaim claim, CancellationToken cancellationToken)
    {
        var entry = _db.Add((object)claim);
        var keyValues = entry.Metadata.FindPrimaryKey()!.Properties.Select(p => entry.Property(p.Name).CurrentValue).ToArray();
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception ex) when (IsInsertRefusal(ex))
        {
            entry.State = EntityState.Detached;
            // The store refused the insert. It is a duplicate claim exactly when a row with this key now exists
            // (provider-agnostic: SQL Server raises DbUpdateException, the in-memory provider ArgumentException).
            if (await _db.FindAsync(claim.GetType(), keyValues, cancellationToken) is not null)
            {
                return false;
            }

            throw;
        }
        catch
        {
            entry.State = EntityState.Detached;
            throw;
        }
    }

    public async Task<bool> TryUpdateAsync(BillingClaim claim, CancellationToken cancellationToken)
    {
        var entry = _db.Entry((object)claim);
        if (entry.State == EntityState.Detached)
        {
            throw new InvalidOperationException("Only claims loaded or added through this store can be updated.");
        }

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another request changed (or removed) the claim first; it owns it now.
            entry.State = EntityState.Detached;
            return false;
        }
    }

    public async Task RemoveAsync(BillingClaim claim, CancellationToken cancellationToken)
    {
        var entry = _db.Entry((object)claim);
        if (entry.State == EntityState.Detached)
        {
            return;
        }

        entry.State = EntityState.Deleted;
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Already changed or removed by another request — nothing left to release.
            entry.State = EntityState.Detached;
        }
    }

    public Task<BillingCustomerLink?> FindCustomerLinkAsync(string customerReference, CancellationToken cancellationToken) =>
        _db.Set<BillingCustomerLink>().FirstOrDefaultAsync(l => l.CustomerReference == customerReference, cancellationToken);

    public Task<SubscriptionEnrollment?> FindEnrollmentAsync(string enrollmentKey, CancellationToken cancellationToken) =>
        _db.Set<SubscriptionEnrollment>().FirstOrDefaultAsync(e => e.EnrollmentKey == enrollmentKey, cancellationToken);

    public async Task<IReadOnlyList<SubscriptionEnrollment>> ListEnrollmentsAsync(string customerReference, CancellationToken cancellationToken) =>
        await _db.Set<SubscriptionEnrollment>().Where(e => e.CustomerReference == customerReference).ToListAsync(cancellationToken);

    private bool IsInsertRefusal(Exception ex) => ex switch
    {
        DbUpdateConcurrencyException => false,
        // Relational providers (SQL Server: primary key violation 2627).
        DbUpdateException => true,
        // EF Core in-memory provider: a second insert of an existing key throws ArgumentException on save.
        ArgumentException when _db.Database.IsInMemory() => true,
        _ => false,
    };
}
