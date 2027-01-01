using System.ComponentModel.DataAnnotations;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

[PrimaryKey(nameof(SiteId), nameof(Reference))]
public sealed class SubscriptionEnrollmentReservation
{
    public long SiteId { get; init; }

    [MaxLength(80)]
    public string Reference { get; init; } = null!;
}

public sealed class SubscriptionEnrollmentReservations
{
    // The in-memory provider has no SQL uniqueness error to handle.
    private static readonly SemaphoreSlim InMemoryGate = new(1);
    private readonly AppIdentityDbContext _database;

    public SubscriptionEnrollmentReservations(AppIdentityDbContext database) => _database = database;

    public async Task<bool> TryReserveAsync(SubscriptionEnrollmentReservation reservation, CancellationToken cancellationToken)
    {
        if (_database.Database.IsInMemory())
        {
            await InMemoryGate.WaitAsync(cancellationToken);
            try
            {
                var existing = await _database.FindAsync<SubscriptionEnrollmentReservation>(
                    new object[] { reservation.SiteId, reservation.Reference }, cancellationToken);
                if (existing is not null)
                {
                    return false;
                }

                await InsertAsync(reservation, cancellationToken);
                return true;
            }
            finally
            {
                InMemoryGate.Release();
            }
        }

        try
        {
            await InsertAsync(reservation, cancellationToken);
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2627 or 2601 })
        {
            _database.Entry(reservation).State = EntityState.Detached;
            return false;
        }
    }

    public async Task ReleaseAsync(SubscriptionEnrollmentReservation reservation, CancellationToken cancellationToken)
    {
        _database.Remove(reservation);
        await _database.SaveChangesAsync(cancellationToken);
    }

    private async Task InsertAsync(SubscriptionEnrollmentReservation reservation, CancellationToken cancellationToken)
    {
        _database.Add(reservation);
        await _database.SaveChangesAsync(cancellationToken);
    }
}
