using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class EnrollmentGate(CatalogContext db)
{
    private static readonly SemaphoreSlim InMemoryLock = new(1);

    public async Task<bool> TryReserveAsync(long siteId, long customerId, string reference, CancellationToken ct)
    {
        var inMemory = db.Database.IsInMemory();
        if (inMemory)
            await InMemoryLock.WaitAsync(ct);

        Task<bool> ExistsAsync() => db.EnrollmentReservations.AnyAsync(r => r.SiteId == siteId && r.CustomerId == customerId
            && r.Reference == reference, ct);

        try
        {
            if (await ExistsAsync())
                return false;

            db.EnrollmentReservations.Add(new EnrollmentReservation
            {
                SiteId = siteId,
                CustomerId = customerId,
                Reference = reference,
                CreatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            // The primary key protects across instances. Treat a failed insert as a replay only
            // if the reservation exists in the database; unrelated storage errors must fail closed.
            if (await ExistsAsync())
                return false;
            throw;
        }
        finally
        {
            if (inMemory)
                InMemoryLock.Release();
        }
    }
}
