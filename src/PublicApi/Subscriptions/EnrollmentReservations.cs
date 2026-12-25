using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class EnrollmentReservations(AppIdentityDbContext db)
{
    private static readonly SemaphoreSlim InMemoryInsertLock = new(1);

    public async Task<SubscriptionEnrollment?> TryReserveAsync(string key, CancellationToken ct)
    {
        // EF's demo provider does not report SQL unique-constraint violations. Serialize just the
        // local insert there; real deployments rely on the primary key across all app instances.
        var inMemory = db.Database.IsInMemory();
        if (inMemory)
            await InMemoryInsertLock.WaitAsync(ct);
        try
        {
            if (await db.SubscriptionEnrollments.AsNoTracking().AnyAsync(x => x.Id == key, ct))
                return null;

            var reservation = new SubscriptionEnrollment { Id = key, CreatedAt = DateTimeOffset.UtcNow };
            db.SubscriptionEnrollments.Add(reservation);
            try
            {
                // Finish granting the reservation once we have decided to dispatch, even if the client disconnects.
                await db.SaveChangesAsync(CancellationToken.None);
                return reservation;
            }
            catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
            {
                db.Entry(reservation).State = EntityState.Detached;
                return null;
            }
        }
        finally
        {
            if (inMemory)
                InMemoryInsertLock.Release();
        }
    }

    public async Task ReleaseRejectedAsync(SubscriptionEnrollment reservation)
    {
        db.SubscriptionEnrollments.Remove(reservation);
        await db.SaveChangesAsync(CancellationToken.None);
    }
}
