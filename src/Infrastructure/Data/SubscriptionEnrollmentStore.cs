using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>EF Core store for <see cref="SubscriptionEnrollment"/> claim rows in <see cref="CatalogContext"/>.</summary>
public class SubscriptionEnrollmentStore : ISubscriptionEnrollmentStore
{
    private readonly CatalogContext _db;

    public SubscriptionEnrollmentStore(CatalogContext db)
    {
        _db = db;
    }

    public async Task<bool> TryClaimAsync(SubscriptionEnrollment enrollment, CancellationToken cancellationToken)
    {
        // A claim for this key may already be tracked by this context (e.g. loaded earlier in the request);
        // that is a refusal too.
        if (_db.ChangeTracker.Entries<SubscriptionEnrollment>()
            .Any(e => e.Entity.UserKey == enrollment.UserKey && e.State != EntityState.Detached))
        {
            return false;
        }

        // Fast path for the common sequential case (a repeat after the first request finished). It is not the
        // guard — two concurrent requests both pass it — the primary-key refusal below is.
        if (await _db.SubscriptionEnrollments.AsNoTracking().AnyAsync(e => e.UserKey == enrollment.UserKey, cancellationToken))
        {
            return false;
        }

        _db.SubscriptionEnrollments.Add(enrollment);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception ex) when (IsDuplicateKey(ex))
        {
            _db.Entry(enrollment).State = EntityState.Detached;
            return false;
        }
    }

    public Task<SubscriptionEnrollment?> GetAsync(string userKey, CancellationToken cancellationToken) =>
        _db.SubscriptionEnrollments.FirstOrDefaultAsync(e => e.UserKey == userKey, cancellationToken);

    public async Task SaveAsync(SubscriptionEnrollment enrollment, CancellationToken cancellationToken)
    {
        if (_db.Entry(enrollment).State == EntityState.Detached)
        {
            _db.SubscriptionEnrollments.Update(enrollment);
        }
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task ReleaseAsync(SubscriptionEnrollment enrollment, CancellationToken cancellationToken)
    {
        _db.SubscriptionEnrollments.Remove(enrollment);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Already released (or changed) by another request — nothing left to release.
            _db.Entry(enrollment).State = EntityState.Detached;
        }
    }

    /// <summary>
    /// The store's refusal of a second row with the same primary key. SQL Server raises a
    /// <see cref="DbUpdateException"/>; the in-memory provider raises an <see cref="ArgumentException"/>
    /// ("An item with the same key has already been added") from its table.
    /// </summary>
    private static bool IsDuplicateKey(Exception ex) =>
        ex is DbUpdateException and not DbUpdateConcurrencyException
        || ex is ArgumentException;
}
