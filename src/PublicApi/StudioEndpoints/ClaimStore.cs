using System;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Claims kept in the catalog database. Each claim is a row whose primary key is refused for a
/// second claimant; every operation uses a context of its own so a refused insert leaves nothing behind.
/// </summary>
public class ClaimStore
{
    private readonly IServiceScopeFactory _scopes;

    public ClaimStore(IServiceScopeFactory scopes)
    {
        _scopes = scopes;
    }

    private async Task<TResult> WithDb<TResult>(Func<CatalogContext, Task<TResult>> work)
    {
        using var scope = _scopes.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<CatalogContext>());
    }

    /// <summary>Inserts the claim; false when another claimant already holds the key.</summary>
    public Task<bool> TryInsertAsync(object entity) => WithDb(async db =>
    {
        try
        {
            db.Add(entity);
            await db.SaveChangesAsync();
            return true;
        }
        catch (DbUpdateException)
        {
            return false;
        }
        catch (Exception ex) when ((ex is InvalidOperationException || ex is ArgumentException)
                                   && ex.Message.Contains("same key", StringComparison.OrdinalIgnoreCase))
        {
            return false;   // the in-memory provider refuses a duplicate key this way
        }
    });

    public Task<StudioBookingClaim?> GetClaimAsync(string key) =>
        WithDb(db => db.StudioBookingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.ClaimKey == key));

    public Task<StudioBookingClaim?> FindBookingAsync(Guid bookingId, string userKey) =>
        WithDb(db => db.StudioBookingClaims.AsNoTracking()
            .FirstOrDefaultAsync(c => c.BookingId == bookingId && c.UserKey == userKey && c.Kind != StudioBookingClaim.KindCancel));

    public Task UpdateClaimAsync(string key, Action<StudioBookingClaim> change) => WithDb(async db =>
    {
        var claim = await db.StudioBookingClaims.FirstOrDefaultAsync(c => c.ClaimKey == key);
        if (claim == null) return 0;
        change(claim);
        return await db.SaveChangesAsync();
    });

    public Task DeleteClaimAsync(string key) => WithDb(async db =>
    {
        var claim = await db.StudioBookingClaims.FirstOrDefaultAsync(c => c.ClaimKey == key);
        if (claim == null) return 0;
        db.StudioBookingClaims.Remove(claim);
        return await db.SaveChangesAsync();
    });

    /// <summary>Retires a cancelled booking: its key is freed for a new booking, its id stays known.</summary>
    public Task ArchiveCancelledAsync(StudioBookingClaim booking) => WithDb(async db =>
    {
        var old = await db.StudioBookingClaims.FirstOrDefaultAsync(c => c.ClaimKey == booking.ClaimKey);
        if (old != null) db.StudioBookingClaims.Remove(old);
        db.StudioBookingClaims.Add(new StudioBookingClaim
        {
            ClaimKey = "cancelled:" + booking.BookingId.ToString("N"),
            BookingId = booking.BookingId,
            Kind = booking.Kind,
            UserKey = booking.UserKey,
            MindbodyClientId = booking.MindbodyClientId,
            State = StudioBookingClaim.Cancelled,
            TargetId = booking.TargetId,
            VisitId = booking.VisitId,
            WaitlistEntryId = booking.WaitlistEntryId,
            AppointmentId = booking.AppointmentId,
            Waitlisted = booking.Waitlisted,
            StartTime = booking.StartTime,
            EndTime = booking.EndTime,
        });
        return await db.SaveChangesAsync();
    });

    public Task<StudioClientLink?> GetLinkAsync(string userKey) =>
        WithDb(db => db.StudioClientLinks.AsNoTracking().FirstOrDefaultAsync(l => l.UserKey == userKey));

    public Task UpdateLinkAsync(string userKey, Action<StudioClientLink> change) => WithDb(async db =>
    {
        var link = await db.StudioClientLinks.FirstOrDefaultAsync(l => l.UserKey == userKey);
        if (link == null) return 0;
        change(link);
        return await db.SaveChangesAsync();
    });

    public Task DeleteLinkAsync(string userKey) => WithDb(async db =>
    {
        var link = await db.StudioClientLinks.FirstOrDefaultAsync(l => l.UserKey == userKey);
        if (link == null) return 0;
        db.StudioClientLinks.Remove(link);
        return await db.SaveChangesAsync();
    });
}
