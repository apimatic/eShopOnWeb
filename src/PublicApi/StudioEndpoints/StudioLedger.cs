using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Remembers which studio bookings were made for which shopper (see <see cref="StudioBooking"/>).</summary>
public class StudioLedger
{
    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioLedger> _logger;

    public StudioLedger(IServiceScopeFactory scopes, TimeProvider time, ILogger<StudioLedger> logger)
    {
        _scopes = scopes;
        _time = time;
        _logger = logger;
    }

    public async Task RecordAsync(string owner, string kind, long bookingId, CancellationToken ct)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
            if (await db.StudioBookings.AnyAsync(b => b.OwnerBuyerId == owner && b.Kind == kind && b.BookingId == bookingId, ct))
            {
                return;
            }

            db.StudioBookings.Add(new StudioBooking { OwnerBuyerId = owner, Kind = kind, BookingId = bookingId, CreatedUtc = _time.GetUtcNow() });
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // a concurrent identical record: the primary key refused the second one, which is what we want
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // the booking itself succeeded; losing the note only means a resent cancel answers 404
            _logger.LogError(ex, "Could not record studio booking {Kind} {BookingId}", kind, bookingId);
        }
    }

    public async Task<bool> ExistsAsync(string owner, string kind, long bookingId, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await db.StudioBookings.AnyAsync(b => b.OwnerBuyerId == owner && b.Kind == kind && b.BookingId == bookingId, ct);
    }
}
