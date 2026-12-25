using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class EnrollmentGuard(AppIdentityDbContext db)
{
    // EF InMemory's duplicate insertion raises a different exception than SQL.
    // Serialize its brief check/insert, never the network calls.
    private static readonly SemaphoreSlim InMemoryGate = new(1, 1);

    public async Task<SubscriptionEnrollment?> TryReserveAsync(string key, CancellationToken ct)
    {
        var inMemory = db.Database.IsInMemory();
        if (inMemory)
            await InMemoryGate.WaitAsync(ct);
        try
        {
            if (await db.Set<SubscriptionEnrollment>().AnyAsync(x => x.Key == key, ct))
                return null;

            var enrollment = new SubscriptionEnrollment { Key = key };
            db.Add(enrollment);
            await db.SaveChangesAsync(ct);
            return enrollment;
        }
        catch (DbUpdateException)
        {
            // A competing replica can insert between the existence check and
            // SaveChanges. Only treat the failure as a loss if the key exists.
            if (await db.Set<SubscriptionEnrollment>().AnyAsync(x => x.Key == key, ct))
                return null;
            throw;
        }
        finally
        {
            if (inMemory)
                InMemoryGate.Release();
        }
    }

    public async Task ReleaseAsync(SubscriptionEnrollment enrollment, CancellationToken ct)
    {
        db.Remove(enrollment);
        await db.SaveChangesAsync(ct);
    }
}
