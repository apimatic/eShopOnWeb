using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Data;

/// <summary>EF Core store for subscription enrollment claims, kept in <see cref="CatalogContext"/>.</summary>
public class SubscriptionEnrollmentStore : ISubscriptionEnrollmentStore
{
    private readonly CatalogContext _db;

    public SubscriptionEnrollmentStore(CatalogContext db)
    {
        _db = db;
    }

    public async Task<bool> TryClaimAsync(SubscriptionEnrollment enrollment, CancellationToken cancellationToken)
    {
        _db.SubscriptionEnrollments.Add(enrollment);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            // The store refused the insert. SQL Server raises DbUpdateException (PK violation 2627); the in-memory
            // provider used in development and tests raises ArgumentException from its key map (pinned by the
            // concurrent-claim test). Classify without naming provider types: if a claim for this user now exists, the
            // refusal was the duplicate guard; any other failure is real and propagates.
            _db.Entry(enrollment).State = EntityState.Detached;
            var claimExists = await _db.SubscriptionEnrollments.AsNoTracking()
                .AnyAsync(e => e.UserKey == enrollment.UserKey, CancellationToken.None);
            if (claimExists)
            {
                return false;
            }
            throw;
        }
    }

    public Task<SubscriptionEnrollment?> GetAsync(string userKey, CancellationToken cancellationToken) =>
        _db.SubscriptionEnrollments.AsNoTracking().FirstOrDefaultAsync(e => e.UserKey == userKey, cancellationToken);

    public async Task UpdateAsync(SubscriptionEnrollment enrollment, CancellationToken cancellationToken)
    {
        _db.SubscriptionEnrollments.Update(enrollment);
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
            // Already released by a concurrent settle: the outcome we wanted.
            _db.Entry(enrollment).State = EntityState.Detached;
        }
    }
}
