using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal interface IEnrollmentReservations
{
    // Only the insert winner may send the enrollment POST. Reservations do not expire.
    Task<bool> TryReserveAsync(string id, CancellationToken ct);
}

internal sealed class SqlEnrollmentReservations(AppIdentityDbContext db, ILogger<SqlEnrollmentReservations> logger)
    : IEnrollmentReservations
{
    public async Task<bool> TryReserveAsync(string id, CancellationToken ct)
    {
        var entry = db.SubscriptionEnrollments.Add(new SubscriptionEnrollment { Id = id });
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        {
            return false;
        }
        catch (DbUpdateException)
        {
            logger.LogError("Could not persist a subscription enrollment reservation.");
            throw BillingException.Unavailable();
        }
        finally
        {
            entry.State = EntityState.Detached;
        }
    }
}

internal sealed class InMemoryEnrollmentReservations : IEnrollmentReservations
{
    private readonly ConcurrentDictionary<string, byte> _reservations = new();

    public Task<bool> TryReserveAsync(string id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(_reservations.TryAdd(id, 0));
    }
}
