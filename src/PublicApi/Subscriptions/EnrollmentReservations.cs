using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class EnrollmentReservations(AppIdentityDbContext db, TimeProvider clock)
{
    private static readonly SemaphoreSlim InMemoryInsertLock = new(1);

    public async Task<SubscriptionEnrollment> GetOrReserveAsync(string key, CancellationToken ct)
    {
        // The SQL primary key arbitrates across replicas. EF's in-memory provider has no
        // SQL constraint exception, so serialize its brief check/insert in-process.
        if (db.Database.IsRelational())
            return await ReserveAsync(key, ct);

        await InMemoryInsertLock.WaitAsync(ct);
        try { return await ReserveAsync(key, ct); }
        finally { InMemoryInsertLock.Release(); }
    }

    private async Task<SubscriptionEnrollment> ReserveAsync(string key, CancellationToken ct)
    {
        var existing = await db.SubscriptionEnrollments.FindAsync([key], ct);
        if (existing is not null)
            return existing;

        var reservation = new SubscriptionEnrollment { Key = key, Token = Guid.NewGuid(), ReservedAt = clock.GetUtcNow() };
        db.SubscriptionEnrollments.Add(reservation);
        try
        {
            await db.SaveChangesAsync(ct);
            return reservation;
        }
        catch (DbUpdateException)
        {
            // A competing insert (or a lost commit response) is safe only if we can read the winner.
            db.Entry(reservation).State = EntityState.Detached;
            existing = await db.SubscriptionEnrollments.FindAsync([key], ct);
            if (existing is null)
                throw;
            return existing;
        }
    }

    public async Task ClearRejectedAsync(SubscriptionEnrollment reservation, CancellationToken ct)
    {
        db.SubscriptionEnrollments.Remove(reservation);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { /* Don't remove a newer attempt. */ }
    }
}
