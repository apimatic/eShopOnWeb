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
/// EF Core implementation of the subscription claims. Claims are refused by the primary key, which
/// both SQL Server and the EF in-memory provider enforce (unlike a unique index, which the in-memory
/// provider ignores). Updates and releases are guarded by the entities' concurrency stamp.
/// </summary>
public class SubscriptionEnrollmentStore : ISubscriptionEnrollmentStore
{
    private readonly CatalogContext _db;
    private readonly TimeProvider _clock;

    public SubscriptionEnrollmentStore(CatalogContext db, TimeProvider clock)
    {
        _db = db;
        _clock = clock;
    }

    public Task<SubscriptionEnrollment?> TryClaimEnrollmentAsync(string userReference, string planHandle, CancellationToken cancellationToken = default) =>
        TryInsertAsync(new SubscriptionEnrollment(userReference, planHandle, _clock.GetUtcNow()),
            ct => _db.SubscriptionEnrollments.AsNoTracking().AnyAsync(e => e.UserReference == userReference && e.PlanHandle == planHandle, ct),
            cancellationToken);

    public async Task<SubscriptionEnrollment?> GetEnrollmentAsync(string userReference, string planHandle, CancellationToken cancellationToken = default)
    {
        DetachTracked<SubscriptionEnrollment>(e => e.UserReference == userReference && e.PlanHandle == planHandle);
        return await _db.SubscriptionEnrollments
            .FirstOrDefaultAsync(e => e.UserReference == userReference && e.PlanHandle == planHandle, cancellationToken);
    }

    public async Task<IReadOnlyList<SubscriptionEnrollment>> ListEnrollmentsAsync(string userReference, CancellationToken cancellationToken = default)
    {
        DetachTracked<SubscriptionEnrollment>(e => e.UserReference == userReference);
        return await _db.SubscriptionEnrollments
            .Where(e => e.UserReference == userReference)
            .ToListAsync(cancellationToken);
    }

    public Task<bool> TrySaveEnrollmentAsync(SubscriptionEnrollment enrollment, CancellationToken cancellationToken = default) =>
        TrySaveTrackedAsync(enrollment, remove: false, cancellationToken);

    public Task<bool> TryReleaseEnrollmentAsync(SubscriptionEnrollment enrollment, CancellationToken cancellationToken = default) =>
        TrySaveTrackedAsync(enrollment, remove: true, cancellationToken);

    public Task<BillingCustomerLink?> TryClaimCustomerLinkAsync(string userReference, CancellationToken cancellationToken = default) =>
        TryInsertAsync(new BillingCustomerLink(userReference, _clock.GetUtcNow()),
            ct => _db.BillingCustomerLinks.AsNoTracking().AnyAsync(l => l.UserReference == userReference, ct),
            cancellationToken);

    public async Task<BillingCustomerLink?> GetCustomerLinkAsync(string userReference, CancellationToken cancellationToken = default)
    {
        DetachTracked<BillingCustomerLink>(l => l.UserReference == userReference);
        return await _db.BillingCustomerLinks.FirstOrDefaultAsync(l => l.UserReference == userReference, cancellationToken);
    }

    public Task<bool> TrySaveCustomerLinkAsync(BillingCustomerLink link, CancellationToken cancellationToken = default) =>
        TrySaveTrackedAsync(link, remove: false, cancellationToken);

    public Task<bool> TryReleaseCustomerLinkAsync(BillingCustomerLink link, CancellationToken cancellationToken = default) =>
        TrySaveTrackedAsync(link, remove: true, cancellationToken);

    private async Task<T?> TryInsertAsync<T>(T entity, Func<CancellationToken, Task<bool>> keyExists, CancellationToken cancellationToken) where T : class
    {
        _db.Add(entity);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return entity;
        }
        catch (Exception ex) when (IsPossibleDuplicateKey(ex))
        {
            _db.Entry(entity).State = EntityState.Detached;
            if (await keyExists(cancellationToken))
            {
                // The store refused the second claim: another request already holds it.
                return null;
            }
            throw;
        }
        catch
        {
            _db.Entry(entity).State = EntityState.Detached;
            throw;
        }
    }

    private async Task<bool> TrySaveTrackedAsync<T>(T entity, bool remove, CancellationToken cancellationToken) where T : class
    {
        var entry = _db.Entry(entity);
        if (entry.State == EntityState.Detached)
        {
            throw new InvalidOperationException($"{typeof(T).Name} must be loaded or claimed through this store before it is saved.");
        }

        if (remove)
        {
            _db.Remove(entity);
        }

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            if (remove)
            {
                entry.State = EntityState.Detached;
            }
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            // Someone else changed or released the row first; drop our stale copy.
            entry.State = EntityState.Detached;
            return false;
        }
    }

    // A relational provider reports a primary-key violation as DbUpdateException; the EF in-memory
    // provider throws ArgumentException ("An item with the same key has already been added") from its
    // table (pinned by MaxioConfigurationAndStoreTest). Either is confirmed as a duplicate only when
    // the key is then found in the store, so unrelated failures are never mistaken for a refusal.
    private static bool IsPossibleDuplicateKey(Exception ex) =>
        ex is ArgumentException || (ex is DbUpdateException && ex is not DbUpdateConcurrencyException);

    private void DetachTracked<T>(Func<T, bool> predicate) where T : class
    {
        foreach (var entry in _db.ChangeTracker.Entries<T>().Where(e => predicate(e.Entity)).ToList())
        {
            entry.State = EntityState.Detached;
        }
    }
}
