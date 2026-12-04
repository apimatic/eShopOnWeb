using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.Extensions.Logging;
using Mb = MindbodyPublicApi.Models;
using Rq = MindbodyPublicApi.Requests;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Booking and cancelling. Every write: claim in the store -> Mindbody call -> record the result.</summary>
public partial class StudioService
{
    // ---------------------------------------------------------------- book a class

    public Task<BookingDto> BookClassAsync(string userName, ClassBookingRequest req, CancellationToken ct) =>
        BookClassCoreAsync(userName, req.ClassId, req, shopperFacing: true, ct);

    public async Task<BookingDto> AdminBookClassAsync(AdminClassBookingRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.ShopperUserName)) throw new StudioException(400, "shopperUserName is required.", "BadRequest");
        var key = Key(req.ShopperUserName);
        var exists = await _db.StudioClientLinks.AnyAsync(l => l.UserKey == key && l.State == StudioClientLink.Active, ct);
        if (!exists)
            throw new StudioException(422, "That shopper is not a studio client yet; they register with their own first booking.", "NotAClient");
        return await BookClassCoreAsync(req.ShopperUserName, req.ClassId, new NewClientDetails(), shopperFacing: false, ct);
    }

    private async Task<BookingDto> BookClassCoreAsync(string userName, int? classId, NewClientDetails details, bool shopperFacing, CancellationToken ct)
    {
        if (classId is null or <= 0) throw new StudioException(400, "classId is required.", "BadRequest");
        using var cts = Budget(ct, WriteBudget);
        var tz = await SiteZoneAsync(cts.Token);
        var link = await EnsureClientAsync(userName, details, cts.Token);
        var clientId = link.MindbodyClientId!;

        // The class must be one the timetable returns (and, for a shopper, one that is open to shoppers).
        var cls = await GetClassAsync(classId.Value, clientId, tz, cts.Token);
        var startUtc = LocalToUtc(cls.StartDateTime!.Value, tz);
        var endUtc = cls.EndDateTime is null ? startUtc : LocalToUtc(cls.EndDateTime.Value, tz);
        var id = $"class:{link.UserKey}:{classId}";

        // A repeat of a booking that already went through is a success, whatever the class looks like now.
        var existing = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id && b.State == StudioBooking.Booked, cts.Token);
        if (existing is not null) return ToDto(existing, tz);

        if (cls.IsCanceled == true) throw new StudioException(409, "This class has been cancelled.", "ClassCancelled");
        if (startUtc <= _time.GetUtcNow().UtcDateTime) throw new StudioException(409, "This class has already started.", "ClassInPast");
        if (shopperFacing && cls.Active == false) throw new StudioException(404, "This class is not open for booking.", "ClassNotAvailable");
        if (cls.MaxCapacity is not null && (cls.TotalBooked ?? 0) >= cls.MaxCapacity)
            throw new StudioException(409, "This class is full.", "ClassFull");

        var (row, mine) = await ClaimBookingAsync(id, () => new StudioBooking
        {
            Id = id, Kind = StudioBooking.Class, UserKey = link.UserKey, MindbodyClientId = clientId, ClassId = classId.Value,
            LocationId = cls.Location?.Id ?? 0, StartUtc = startUtc, EndUtc = endUtc,
        }, ReconcileClassAsync, tz, cts.Token);
        if (!mine) return ToDto(row, tz);

        try
        {
            var r = await _mb.CallAsync((c, site, tok, x) => c.ClassApi.AddClientToClass(new Rq.ClassApi.AddClientToClassOperationRequest
            {
                SiteId = site, Authorization = tok,
                Body = new Mb.AddClientToClassRequest { ClientId = clientId, ClassId = classId.Value },
            }, cancellationToken: x), true, cts.Token);
            if (r.Visit?.WaitlistEntryId is not null)
                throw new StudioException(409, "This class is full.", "ClassFull");
            row = await SetBookedAsync(row, r.Visit?.Id, ct);
            _logger.LogInformation("Booked class {ClassId} as booking {BookingId}", classId, row.MindbodyBookingId);
            return ToDto(row, tz);
        }
        catch (StudioUnknownOutcomeException)
        {
            var settled = await ReconcileClassAsync(row, tz, CancellationToken.None);
            if (settled is not null) return ToDto(settled, tz);
            await MarkAsync(row, StudioBooking.Unknown);
            throw;
        }
        catch (StudioException)
        {
            await ReleaseAsync(row);
            throw;
        }
    }

    private async Task<Mb.Class> GetClassAsync(int classId, string clientId, TimeZoneInfo tz, CancellationToken ct)
    {
        var r = await _mb.CallAsync((c, site, tok, x) => c.ClassApi.GetClasses(new Rq.ClassApi.GetClassesOperationRequest
        {
            SiteId = site, Authorization = tok, RequestClassIds = [classId], RequestClientId = clientId,
            RequestStartDateTime = LocalOffset(DateTime.UtcNow.Date.AddDays(-1), tz), RequestEndDateTime = LocalOffset(DateTime.UtcNow.Date.AddDays(90), tz),
            RequestHideCanceledClasses = false, RequestLimit = 10,
        }, cancellationToken: x), false, ct);
        var cls = r.Classes?.FirstOrDefault(c => c.Id == classId);
        if (cls?.StartDateTime is null) throw new StudioException(404, $"Class {classId} is not in the timetable.", "UnknownClass");
        return cls;
    }

    // ---------------------------------------------------------------- book a one-to-one session

    public async Task<BookingDto> BookAppointmentAsync(string userName, AppointmentBookingRequest req, CancellationToken ct)
    {
        if (req.SessionTypeId is null or <= 0) throw new StudioException(400, "sessionTypeId is required.", "BadRequest");
        if (string.IsNullOrWhiteSpace(req.StartTime)) throw new StudioException(400, "startTime is required.", "BadRequest");
        using var cts = Budget(ct, WriteBudget);
        var tz = await SiteZoneAsync(cts.Token);
        var type = await AppointmentTypeAsync(req.SessionTypeId.Value, cts.Token);

        DateTime startUtc;
        if (HasOffset(req.StartTime) && DateTimeOffset.TryParse(req.StartTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            startUtc = parsed.UtcDateTime;
        else if (DateTime.TryParse(req.StartTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out var wallTime))
        {
            var wall = DateTime.SpecifyKind(wallTime, DateTimeKind.Unspecified);
            if (tz.IsInvalidTime(wall)) throw new StudioException(400, "That local time does not exist.", "BadRequest");
            startUtc = TimeZoneInfo.ConvertTimeToUtc(wall, tz);
        }
        else throw new StudioException(400, "startTime must be an ISO-8601 date-time.", "BadRequest");
        if (startUtc <= _time.GetUtcNow().UtcDateTime) throw new StudioException(409, "That time has already passed.", "TimeInPast");

        var link = await EnsureClientAsync(userName, req, cts.Token);
        var clientId = link.MindbodyClientId!;
        var length = type.DefaultTimeLength ?? 60;
        var id = $"appt:{link.UserKey}:{type.Id}:{startUtc.Ticks}";

        var existing = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id && b.State == StudioBooking.Booked, cts.Token);
        if (existing is not null) return ToDto(existing, tz);

        // The start must come from an availability Mindbody returns for this session type.
        var startLocal = TimeZoneInfo.ConvertTimeFromUtc(startUtc, tz);
        var day = startLocal.Date;
        var avail = await _mb.CallAsync((c, site, tok, x) => c.AppointmentApi.GetBookableItems(new Rq.AppointmentApi.GetBookableItemsOperationRequest
        {
            SiteId = site, Authorization = tok, RequestSessionTypeIds = [type.Id!.Value],
            RequestStartDate = LocalOffset(day, tz), RequestEndDate = LocalOffset(day.AddDays(1).AddSeconds(-1), tz),
            RequestStaffIds = req.StaffId is null ? null : [req.StaffId.Value],
            RequestLocationIds = req.LocationId is null ? null : [req.LocationId.Value],
            RequestLimit = 200,
        }, cancellationToken: x), false, cts.Token);
        var slot = avail.Availabilities?.FirstOrDefault(a =>
            a.StartDateTime is not null && a.Staff?.Id is not null && a.Location?.Id is not null
            && a.StartDateTime.Value.DateTime <= startLocal
            && (a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime).Value.DateTime >= startLocal
            && (req.StaffId is null || a.Staff.Id == req.StaffId) && (req.LocationId is null || a.Location.Id == req.LocationId));
        if (slot is null)
            throw new StudioException(409, "No trainer is available for that session type at that time.", "TimeNotAvailable");

        var (row, mine) = await ClaimBookingAsync(id, () => new StudioBooking
        {
            Id = id, Kind = StudioBooking.Appointment, UserKey = link.UserKey, MindbodyClientId = clientId,
            SessionTypeId = type.Id!.Value, LocationId = slot.Location!.Id!.Value, StaffId = slot.Staff!.Id!.Value,
            StartUtc = startUtc, EndUtc = startUtc.AddMinutes(length),
        }, ReconcileAppointmentAsync, tz, cts.Token);
        if (!mine) return ToDto(row, tz);

        try
        {
            var r = await _mb.CallAsync((c, site, tok, x) => c.AppointmentApi.AddAppointment(new Rq.AppointmentApi.AddAppointmentOperationRequest
            {
                SiteId = site, Authorization = tok,
                Body = new Mb.AddAppointmentRequest
                {
                    ClientId = clientId, LocationId = row.LocationId, SessionTypeId = row.SessionTypeId, StaffId = row.StaffId,
                    StartDateTime = LocalOffset(TimeZoneInfo.ConvertTimeFromUtc(row.StartUtc, tz), tz),
                    EndDateTime = LocalOffset(TimeZoneInfo.ConvertTimeFromUtc(row.EndUtc, tz), tz),
                    ApplyPayment = false,
                },
            }, cancellationToken: x), true, cts.Token);
            row = await SetBookedAsync(row, r.Appointment?.Id, ct);
            _logger.LogInformation("Booked session type {SessionTypeId} as booking {BookingId}", row.SessionTypeId, row.MindbodyBookingId);
            return ToDto(row, tz);
        }
        catch (StudioUnknownOutcomeException)
        {
            var settled = await ReconcileAppointmentAsync(row, tz, CancellationToken.None);
            if (settled is not null) return ToDto(settled, tz);
            await MarkAsync(row, StudioBooking.Unknown);
            throw;
        }
        catch (StudioException)
        {
            await ReleaseAsync(row);
            throw;
        }
    }

    private static bool HasOffset(string s)
    {
        s = s.Trim();
        return s.EndsWith("Z", StringComparison.OrdinalIgnoreCase)
            || (s.Length > 6 && (s[^6] is '+' or '-') && s[^3] == ':' && s.Contains('T'));
    }

    // ---------------------------------------------------------------- booking claims

    /// <summary>
    /// Claim, then the caller does the SDK call. Returns (row, true) when this caller owns the claim.
    /// A second caller is refused by the primary key and gets the first caller's result.
    /// </summary>
    private async Task<(StudioBooking Row, bool Mine)> ClaimBookingAsync(string id, Func<StudioBooking> create,
        Func<StudioBooking, TimeZoneInfo, CancellationToken, Task<StudioBooking?>> reconcile, TimeZoneInfo tz, CancellationToken ct)
    {
        var fresh = create();
        _db.StudioBookings.Add(fresh);
        try
        {
            await _db.SaveChangesAsync(ct);
            return (fresh, true);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            // The primary key refused the second claim (the in-memory store raises InvalidOperationException or ArgumentException for it).
            _db.ChangeTracker.Clear();
        }

        for (var i = 0; i < 20; i++)
        {
            var row = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id, ct);
            if (row is null) return await ClaimBookingAsync(id, create, reconcile, tz, ct);
            if (row.State == StudioBooking.Booked) return (row, false);
            if (row.State == StudioBooking.Cancelled)
            {
                if (await TryReopenAsync(row, fresh)) { fresh.Version = row.Version + 1; return (fresh, true); }
            }
            else if (row.State == StudioBooking.Unknown || (row.State == StudioBooking.Pending && row.UpdatedUtc < DateTime.UtcNow.AddSeconds(-30)))
            {
                var settled = await reconcile(row, tz, ct);
                if (settled is not null) return (settled, false);
                if (await TryReopenAsync(row, fresh)) { fresh.Version = row.Version + 1; return (fresh, true); }
            }
            else await Task.Delay(500, ct);
        }
        throw new StudioException(409, "This booking is still being processed. Please retry shortly.", "BookingInProgress");
    }

    /// <summary>
    /// Changes one booking row. When <paramref name="expectedVersion"/> is given, the change only lands if the row
    /// still has that version (the concurrency token), so exactly one of several concurrent callers wins.
    /// </summary>
    private async Task<bool> UpdateBookingAsync(string id, Func<StudioBooking, bool> mutate, int? expectedVersion = null)
    {
        var b = await _db.StudioBookings.FirstOrDefaultAsync(x => x.Id == id, CancellationToken.None);
        if (b is null || (expectedVersion is not null && b.Version != expectedVersion) || !mutate(b))
        {
            _db.ChangeTracker.Clear();
            return false;
        }
        b.Version += 1;
        b.UpdatedUtc = DateTime.UtcNow;
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
        finally
        {
            _db.ChangeTracker.Clear();
        }
    }

    /// <summary>Takes over a finished or unsettled row with a conditional update on its version.</summary>
    private Task<bool> TryReopenAsync(StudioBooking old, StudioBooking fresh) =>
        UpdateBookingAsync(old.Id, b =>
        {
            b.State = StudioBooking.Pending; b.MindbodyBookingId = null;
            b.StartUtc = fresh.StartUtc; b.EndUtc = fresh.EndUtc; b.LocationId = fresh.LocationId; b.StaffId = fresh.StaffId;
            return true;
        }, old.Version);

    private async Task<StudioBooking> SetBookedAsync(StudioBooking row, long? mindbodyId, CancellationToken ct)
    {
        if (mindbodyId is null)
            throw new StudioUnknownOutcomeException(new InvalidOperationException("Mindbody returned no booking id."));
        await UpdateBookingAsync(row.Id, b => { b.State = StudioBooking.Booked; b.MindbodyBookingId = mindbodyId; return true; });
        return await _db.StudioBookings.AsNoTracking().FirstAsync(b => b.Id == row.Id, ct);
    }

    private Task MarkAsync(StudioBooking row, string state) =>
        UpdateBookingAsync(row.Id, b => { b.State = state; return true; });

    /// <summary>Mindbody refused: free the claim (a re-opened row goes back to Cancelled).</summary>
    private async Task ReleaseAsync(StudioBooking row)
    {
        if (row.Version == 0)
        {
            var b = await _db.StudioBookings.FirstOrDefaultAsync(x => x.Id == row.Id && x.State == StudioBooking.Pending, CancellationToken.None);
            if (b is not null) { _db.StudioBookings.Remove(b); await _db.SaveChangesAsync(CancellationToken.None); }
            _db.ChangeTracker.Clear();
        }
        else
            await MarkAsync(row, StudioBooking.Cancelled);
    }

    // ---------------------------------------------------------------- unknown outcome: re-read Mindbody

    private async Task<StudioBooking?> ReconcileClassAsync(StudioBooking row, TimeZoneInfo tz, CancellationToken ct)
    {
        try
        {
            var visit = (await ScheduleAsync(row, tz, ct)).FirstOrDefault(v => v.ClassId == row.ClassId && v.Id is not null);
            return visit is null ? null : await SetBookedAsync(row, visit.Id, ct);
        }
        catch (StudioException) { return null; }
    }

    private async Task<List<Mb.VisitWithWaitlistInfo>> ScheduleAsync(StudioBooking row, TimeZoneInfo tz, CancellationToken ct)
    {
        var day = TimeZoneInfo.ConvertTimeFromUtc(row.StartUtc, tz).Date;
        var (visits, _, _) = await _mb.ReadAllAsync<Mb.VisitWithWaitlistInfo>(async (off, lim, t) =>
        {
            var r = await _mb.CallAsync((c, site, tok, x) => c.ClientApi.GetClientSchedule(new Rq.ClientApi.GetClientScheduleOperationRequest
            {
                SiteId = site, Authorization = tok, RequestClientId = row.MindbodyClientId,
                RequestStartDate = LocalOffset(day, tz), RequestEndDate = LocalOffset(day.AddDays(1), tz),
                RequestLimit = lim, RequestOffset = off,
            }, cancellationToken: x), false, t);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        }, ct);
        return visits;
    }

    private async Task<StudioBooking?> ReconcileAppointmentAsync(StudioBooking row, TimeZoneInfo tz, CancellationToken ct)
    {
        try
        {
            var day = TimeZoneInfo.ConvertTimeFromUtc(row.StartUtc, tz).Date;
            var r = await _mb.CallAsync((c, site, tok, x) => c.AppointmentApi.GetStaffAppointments(new Rq.AppointmentApi.GetStaffAppointmentsOperationRequest
            {
                SiteId = site, Authorization = tok, RequestClientId = row.MindbodyClientId,
                RequestStartDate = LocalOffset(day, tz), RequestEndDate = LocalOffset(day.AddDays(1), tz), RequestLimit = 100,
            }, cancellationToken: x), false, ct);
            var a = r.Appointments?.FirstOrDefault(p => p.SessionTypeId == row.SessionTypeId && p.Id is not null
                && p.StartDateTime is not null && LocalToUtc(p.StartDateTime.Value, tz) == row.StartUtc
                && p.ClientId == row.MindbodyClientId && !IsCancelled(p.Status));
            return a is null ? null : await SetBookedAsync(row, a.Id, ct);
        }
        catch (StudioException) { return null; }
    }

    private static bool IsCancelled(Mb.Enums.Status? s) =>
        s is not null && (s == Mb.Enums.Status.Cancelled || s == Mb.Enums.Status.LateCancelled);

    // ---------------------------------------------------------------- cancel

    public Task<CancelDto> CancelClassAsync(string userName, long bookingId, CancellationToken ct) =>
        CancelAsync(userName, bookingId, StudioBooking.Class, ct);

    public Task<CancelDto> CancelAppointmentAsync(string userName, long bookingId, CancellationToken ct) =>
        CancelAsync(userName, bookingId, StudioBooking.Appointment, ct);

    private async Task<CancelDto> CancelAsync(string userName, long bookingId, string kind, CancellationToken ct)
    {
        using var cts = Budget(ct, WriteBudget);
        var key = Key(userName);
        // Only the owner's bookings are found; anything else is a 404 so other people's ids stay hidden.
        var row = await _db.StudioBookings.AsNoTracking()
            .FirstOrDefaultAsync(b => b.Kind == kind && b.MindbodyBookingId == bookingId && b.UserKey == key, cts.Token)
            ?? throw new StudioException(404, "No such booking.", "UnknownBooking");
        var done = new CancelDto(bookingId.ToString(), StudioBooking.Cancelled);
        if (row.State == StudioBooking.Cancelled) return done; // a replay of an earlier cancel is a success

        // Claim the cancel: a conditional update on the row version lets exactly one caller through.
        var claimed = row.State is StudioBooking.Booked or StudioBooking.Unknown
            && await UpdateBookingAsync(row.Id, b => { b.State = StudioBooking.Cancelling; return true; }, row.Version);
        if (!claimed)
        {
            for (var i = 0; i < 20; i++)
            {
                var cur = await _db.StudioBookings.AsNoTracking().FirstAsync(b => b.Id == row.Id, cts.Token);
                if (cur.State == StudioBooking.Cancelled) return done;
                if (cur.State == StudioBooking.Booked) return await CancelAsync(userName, bookingId, kind, ct);
                await Task.Delay(500, cts.Token);
            }
            throw new StudioException(409, "This booking is already being cancelled. Please retry shortly.", "CancelInProgress");
        }

        try
        {
            if (kind == StudioBooking.Class)
            {
                await _mb.CallAsync((c, site, tok, x) => c.ClassApi.RemoveClientFromClass(new Rq.ClassApi.RemoveClientFromClassOperationRequest
                {
                    SiteId = site, Authorization = tok,
                    Body = new Mb.RemoveClientFromClassRequest { ClassId = row.ClassId, ClientId = row.MindbodyClientId, VisitId = (int)bookingId },
                }, cancellationToken: x), true, cts.Token);
            }
            else
            {
                await _mb.CallAsync((c, site, tok, x) => c.AppointmentApi.UpdateAppointment(new Rq.AppointmentApi.UpdateAppointmentOperationRequest
                {
                    SiteId = site, Authorization = tok,
                    Body = new Mb.UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel" },
                }, cancellationToken: x), true, cts.Token);
            }
            await MarkAsync(row, StudioBooking.Cancelled);
            _logger.LogInformation("Cancelled {Kind} booking {BookingId}", kind, bookingId);
            return done;
        }
        catch (StudioUnknownOutcomeException)
        {
            if (await IsGoneAsync(row, kind, CancellationToken.None))
            {
                await MarkAsync(row, StudioBooking.Cancelled);
                return done;
            }
            await MarkAsync(row, StudioBooking.Unknown);
            throw;
        }
        catch (StudioException)
        {
            await MarkAsync(row, StudioBooking.Booked);
            throw;
        }
    }

    private async Task<bool> IsGoneAsync(StudioBooking row, string kind, CancellationToken ct)
    {
        try
        {
            var tz = await SiteZoneAsync(ct);
            if (kind == StudioBooking.Class)
                return !(await ScheduleAsync(row, tz, ct)).Any(v => v.Id == row.MindbodyBookingId);
            var day = TimeZoneInfo.ConvertTimeFromUtc(row.StartUtc, tz).Date;
            var r = await _mb.CallAsync((c, site, tok, x) => c.AppointmentApi.GetStaffAppointments(new Rq.AppointmentApi.GetStaffAppointmentsOperationRequest
            {
                SiteId = site, Authorization = tok, RequestAppointmentIds = [(int)row.MindbodyBookingId!.Value],
                RequestStartDate = LocalOffset(day, tz), RequestEndDate = LocalOffset(day.AddDays(1), tz),
            }, cancellationToken: x), false, ct);
            var a = r.Appointments?.FirstOrDefault(p => p.Id == row.MindbodyBookingId);
            return a is null || IsCancelled(a.Status);
        }
        catch (StudioException) { return false; }
    }

    // ---------------------------------------------------------------- shape

    private static BookingDto ToDto(StudioBooking b, TimeZoneInfo tz) =>
        new(b.MindbodyBookingId?.ToString() ?? "", b.Kind, "Booked", Iso(b.StartUtc, tz), Iso(b.EndUtc, tz),
            b.Kind == StudioBooking.Class ? b.ClassId : null, b.Kind == StudioBooking.Appointment ? b.SessionTypeId : null);
}
