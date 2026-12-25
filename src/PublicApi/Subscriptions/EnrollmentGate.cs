using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class InMemoryEnrollments
{
    public ConcurrentDictionary<string, byte> Reservations { get; } = new();
}

internal sealed class EnrollmentGate(CatalogContext db, InMemoryEnrollments inMemory)
{
    public async Task<bool> TryReserveAsync(string reference, CancellationToken cancellationToken)
    {
        if (db.Database.IsInMemory())
            return inMemory.Reservations.TryAdd(reference, 0);

        var enrollment = new SubscriptionEnrollment { Id = reference, ReservedAt = DateTimeOffset.UtcNow };
        db.SubscriptionEnrollments.Add(enrollment);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            db.Entry(enrollment).State = EntityState.Detached;
            return false;
        }
    }

    // Release only when Maxio gave a definitive validation rejection, never on a transport error.
    public async Task ReleaseAsync(string reference, CancellationToken cancellationToken)
    {
        if (db.Database.IsInMemory())
            inMemory.Reservations.TryRemove(reference, out _);
        else
            await db.SubscriptionEnrollments.Where(row => row.Id == reference).ExecuteDeleteAsync(cancellationToken);
    }
}
