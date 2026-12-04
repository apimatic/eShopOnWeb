using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Books and cancels classes and one-to-one sessions. Every Mindbody write follows one order:
/// claim (a row whose primary key refuses a second claimant) -> Mindbody call -> record the result.
/// </summary>
public class StudioBookingService
{
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(40);
    private static readonly TimeSpan WaitBudget = TimeSpan.FromSeconds(15);

    private readonly CatalogContext _db;
    private readonly MindbodyGateway _gw;
    private readonly StudioSiteContext _site;
    private readonly StudioCatalogService _catalog;
    private readonly StudioClientService _clients;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioBookingService> _logger;

    public StudioBookingService(CatalogContext db, MindbodyGateway gw, StudioSiteContext site, StudioCatalogService catalog,
        StudioClientService clients, TimeProvider time, ILogger<StudioBookingService> logger)
    {
        _db = db;
        _gw = gw;
        _site = site;
        _catalog = catalog;
        _clients = clients;
        _time = time;
        _logger = logger;
    }

    // ---------------------------------------------------------------- classes

    /// <param name="admin">Front-desk booking: any non-cancelled class of the timetable, not only those shoppers can see.</param>
    public async Task<BookingDto> BookClassAsync(string userName, string email, int classId, StudioClientDetails? details, bool admin, CancellationToken ct)
    {
        if (classId <= 0)
            throw StudioException.BadRequest("classId is required.");

        var key = $"class:{userName.ToLowerInvariant()}:{classId}";
        var replay = await FindBookedByClaimAsync(key, ct);
        if (replay is not null)
            return ToDto(replay); // a repeated request gets the original booking back

        var zone = await _site.GetZoneAsync(ct);
        var cls = await FindClassAsync(classId, admin, ct);
        if (cls is null)
            throw StudioException.NotFound($"Class {classId} was not found" + (admin ? "." : " or is not open to shoppers."));
        if (cls.IsCanceled == true)
            throw StudioException.Conflict("The class has been cancelled.");
        if (!admin && !StudioCatalogService.IsBookableByShoppers(cls))
            throw StudioException.Conflict("The class is not open for booking (it may be full or outside the booking window).");
        var start = StudioSiteContext.AtSite(cls.StartDateTime ?? throw StudioException.Unavailable("The class has no start time."), zone);
        var end = StudioSiteContext.AtSite(cls.EndDateTime ?? cls.StartDateTime.Value, zone);
        if (end <= _time.GetUtcNow())
            throw StudioException.Conflict("The class is over.");
        if (cls.MaxCapacity is { } max && cls.TotalBooked is { } booked && booked >= max)
            throw StudioException.Conflict("The class is full.");

        var clientId = await _clients.EnsureAsync(userName, email, details, ct);

        var booking = new StudioBooking
        {
            UserName = userName,
            Kind = StudioBooking.KindClass,
            MindbodyClientId = clientId,
            ClaimKey = key,
            ClassId = classId,
            LocationId = cls.Location?.Id,
            StartTime = start,
            EndTime = end,
        };
        var winner = await ClaimAsync(booking, ct);
        if (winner is not null)
            return ToDto(winner);

        try
        {
            var response = await _gw.WriteAsync(token => _gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                Body = new AddClientToClassRequest
                {
                    ClientId = clientId,
                    ClassId = classId,
                    BookAsDropIn = true,
                },
            }, cancellationToken: ct), ct);

            var visit = response.Visit;
            if (visit?.Id is null)
            {
                if (visit?.WaitlistEntryId is not null)
                {
                    await ReleaseAsync(booking.Id);
                    throw StudioException.Conflict("The class is full.");
                }
                throw new AmbiguousWriteException(new InvalidOperationException("AddClientToClass answered without a visit."));
            }
            return ToDto(await MarkBookedAsync(booking.Id, visit.Id, null));
        }
        catch (StudioException)
        {
            await ReleaseAsync(booking.Id);
            throw;
        }
        catch (AmbiguousWriteException)
        {
            var settled = await SettleAsync(booking.Id, ct);
            if (settled is { Status: StudioBooking.Booked })
                return ToDto(settled);
            throw StudioException.Unavailable("The studio system did not answer; please try again.");
        }
    }

    private async Task<Class?> FindClassAsync(int classId, bool admin, CancellationToken ct)
    {
        var today = await _catalog.TodayAsync(ct);
        var zone = await _site.GetZoneAsync(ct);
        var r = await _gw.ReadAsync(token => _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = token,
            RequestClassIds = [classId],
            RequestStartDateTime = StudioSiteContext.DayMarker(today.AddDays(-1), zone),
            RequestEndDateTime = StudioSiteContext.DayMarker(today.AddDays(366), zone),
            RequestHideCanceledClasses = admin ? null : true,
            RequestSchedulingWindow = admin ? null : true,
        }, cancellationToken: ct), ct);
        return r.Classes?.FirstOrDefault(c => c.Id == classId);
    }

    // ----------------------------------------------------------- appointments

    public async Task<BookingDto> BookAppointmentAsync(string userName, string email, BookAppointmentRequest req, CancellationToken ct)
    {
        if (req.SessionTypeId <= 0) throw StudioException.BadRequest("sessionTypeId is required.");
        if (req.LocationId <= 0) throw StudioException.BadRequest("locationId is required.");
        if (req.StartTime == default) throw StudioException.BadRequest("startTime is required.");

        var startUtc = req.StartTime.ToUniversalTime();
        var key = $"appt:{userName.ToLowerInvariant()}:{req.SessionTypeId}:{startUtc:yyyyMMddTHHmmssZ}";
        var replay = await FindBookedByClaimAsync(key, ct);
        if (replay is not null)
            return ToDto(replay);

        if (startUtc <= _time.GetUtcNow())
            throw StudioException.BadRequest("startTime is in the past.");

        var sessionType = await _catalog.GetAppointmentSessionTypeAsync(req.SessionTypeId, ct);
        var locations = await _site.GetLocationsAsync(ct);
        if (locations.All(l => l.Id != req.LocationId))
            throw StudioException.NotFound($"Location {req.LocationId} does not exist.");

        var zone = await _site.GetZoneAsync(ct);
        var startLocal = TimeZoneInfo.ConvertTime(startUtc, zone);
        var length = sessionType.DefaultTimeLength is > 0 ? sessionType.DefaultTimeLength : sessionType.StaffTimeLength is > 0 ? sessionType.StaffTimeLength : null;
        var staffId = await FindAvailableStaffAsync(req, startLocal, length, zone, ct);

        var clientId = await _clients.EnsureAsync(userName, email, req.Client, ct);

        var booking = new StudioBooking
        {
            UserName = userName,
            Kind = StudioBooking.KindAppointment,
            MindbodyClientId = clientId,
            ClaimKey = key,
            SessionTypeId = req.SessionTypeId,
            LocationId = req.LocationId,
            StartTime = startLocal,
            EndTime = length is { } l ? startLocal.AddMinutes(l) : null,
        };
        var winner = await ClaimAsync(booking, ct);
        if (winner is not null)
            return ToDto(winner);

        try
        {
            var wall = new DateTimeOffset(DateTime.SpecifyKind(startLocal.DateTime, DateTimeKind.Unspecified), TimeSpan.Zero);
            var response = await _gw.WriteAsync(token => _gw.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                Body = new AddAppointmentRequest
                {
                    ClientId = clientId,
                    LocationId = req.LocationId,
                    SessionTypeId = req.SessionTypeId,
                    StaffId = staffId,
                    StartDateTime = wall,
                    PartnerExternalId = booking.Id,
                },
            }, cancellationToken: ct), ct);

            var appt = response.Appointment;
            if (appt?.Id is null)
                throw new AmbiguousWriteException(new InvalidOperationException("AddAppointment answered without an appointment."));
            return ToDto(await MarkBookedAsync(booking.Id, null, appt.Id));
        }
        catch (StudioException)
        {
            await ReleaseAsync(booking.Id);
            throw;
        }
        catch (AmbiguousWriteException)
        {
            var settled = await SettleAsync(booking.Id, ct);
            if (settled is { Status: StudioBooking.Booked })
                return ToDto(settled);
            throw StudioException.Unavailable("The studio system did not answer; please try again.");
        }
    }

    private async Task<long> FindAvailableStaffAsync(BookAppointmentRequest req, DateTimeOffset startLocal, int? length, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(startLocal.DateTime);
        var (items, complete, _) = await StudioSiteContext.WalkAsync(async offset =>
        {
            var r = await _gw.ReadAsync(token => _gw.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestSessionTypeIds = [req.SessionTypeId],
                RequestLocationIds = [req.LocationId],
                RequestStaffIds = req.StaffId is { } s ? [s] : null,
                RequestStartDate = StudioSiteContext.DayMarker(day, zone),
                RequestEndDate = StudioSiteContext.DayMarker(day, zone),
                RequestLimit = StudioSiteContext.PageSize,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return ((IReadOnlyList<Availability>?)r.Availabilities, r.PaginationResponse);
        });

        var wanted = startLocal.DateTime;
        foreach (var a in items)
        {
            if (a.ShowPublic == false || a.Staff?.Id is not { } staff || a.StartDateTime is null) continue;
            if (a.Location?.Id != req.LocationId || a.SessionType?.Id != req.SessionTypeId) continue;
            if (req.StaffId is { } want && want != staff) continue;
            var from = a.StartDateTime.Value.DateTime;
            var latestStart = (a.BookableEndDateTime ?? a.EndDateTime)?.DateTime;
            if (latestStart is null) continue;
            if (a.BookableEndDateTime is null && length is { } l) latestStart = latestStart.Value.AddMinutes(-l);
            if (wanted >= from && wanted <= latestStart)
                return staff;
        }

        if (!complete)
            throw StudioException.Unavailable("The studio's availability could not be read in full; please try again.");
        throw StudioException.Conflict("No trainer is available for that session type, place and time.");
    }

    // ----------------------------------------------------------------- cancel

    public async Task<StudioBooking> CancelAsync(string userName, string bookingId, string kind, CancellationToken ct)
    {
        var started = _time.GetTimestamp();
        while (true)
        {
            _db.ChangeTracker.Clear();
            var booking = await _db.StudioBookings.FirstOrDefaultAsync(b => b.Id == bookingId && b.UserName == userName && b.Kind == kind, ct);
            if (booking is null)
                throw StudioException.NotFound("Booking not found.");

            switch (booking.Status)
            {
                case StudioBooking.Cancelled:
                    return booking; // a repeated cancel is the same success
                case StudioBooking.Booked:
                    break;
                default:
                    // Claiming / Cancelling / Unknown: another request is working on it, or it needs settling.
                    if (_time.GetUtcNow().UtcDateTime - booking.UpdatedUtc > StaleAfter)
                        await SettleAsync(booking.Id, ct);
                    else if (_time.GetElapsedTime(started) > WaitBudget)
                        throw StudioException.Unavailable("The booking is still being processed; please try again.");
                    else
                        await Task.Delay(400, ct);
                    continue;
            }

            if (booking.StartTime is { } s && s <= _time.GetUtcNow())
                throw StudioException.Conflict("The booking has already started and can no longer be cancelled here.");

            booking.Status = StudioBooking.Cancelling;
            booking.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
            booking.ConcurrencyStamp = Guid.NewGuid();
            // The claim on the cancellation: its primary key refuses a second cancel of the same booking.
            _db.StudioBookingClaims.Add(new StudioBookingClaim { Key = CancelKey(booking.Id), BookingId = booking.Id, CreatedUtc = booking.UpdatedUtc });
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ClaimRefused(ex) || ex is DbUpdateConcurrencyException)
            {
                continue; // a concurrent cancel won; the next pass sees its state
            }

            try
            {
                if (kind == StudioBooking.KindClass)
                {
                    await _gw.WriteAsync(token => _gw.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                    {
                        SiteId = _gw.SiteId,
                        Authorization = token,
                        Body = new RemoveClientFromClassRequest
                        {
                            ClassId = booking.ClassId!.Value,
                            ClientId = booking.MindbodyClientId,
                            VisitId = booking.VisitId is { } v && v <= int.MaxValue ? (int)v : null,
                        },
                    }, cancellationToken: ct), ct);
                }
                else
                {
                    await _gw.WriteAsync(token => _gw.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                    {
                        SiteId = _gw.SiteId,
                        Authorization = token,
                        Body = new UpdateAppointmentRequest { AppointmentId = booking.AppointmentId!.Value, Execute = "cancel" },
                    }, cancellationToken: ct), ct);
                }
                return await MarkCancelledAsync(booking.Id);
            }
            catch (StudioException)
            {
                await SetStatusAsync(booking.Id, StudioBooking.Booked);
                throw;
            }
            catch (AmbiguousWriteException)
            {
                var settled = await SettleAsync(booking.Id, ct);
                if (settled is { Status: StudioBooking.Cancelled })
                    return settled;
                throw StudioException.Unavailable("The studio system did not answer; please try again.");
            }
        }
    }

    // -------------------------------------------------------------- reconcile

    /// <summary>
    /// Settles a booking whose Mindbody write may or may not have happened by reading the studio's own records.
    /// Claiming -> Booked / released; Cancelling -> Cancelled / Booked. A failed read leaves it Unknown.
    /// </summary>
    public async Task<StudioBooking?> SettleAsync(string bookingId, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        var b = await _db.StudioBookings.FirstOrDefaultAsync(x => x.Id == bookingId, ct);
        if (b is null || b.Status is StudioBooking.Booked or StudioBooking.Cancelled) return b;

        bool present;
        long? visitId = null;
        long? appointmentId = b.AppointmentId;
        try
        {
            var zone = await _site.GetZoneAsync(ct);
            if (b.Kind == StudioBooking.KindClass)
            {
                var start = b.StartTime ?? _time.GetUtcNow();
                var day = DateOnly.FromDateTime(start.DateTime);
                var (visits, _, _) = await StudioSiteContext.WalkAsync(async offset =>
                {
                    var r = await _gw.ReadAsync(token => _gw.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
                    {
                        SiteId = _gw.SiteId,
                        Authorization = token,
                        RequestClientId = b.MindbodyClientId,
                        RequestStartDate = StudioSiteContext.DayMarker(day.AddDays(-1), zone),
                        RequestEndDate = StudioSiteContext.DayMarker(day.AddDays(1), zone),
                        RequestIncludeWaitlistEntries = true,
                        RequestLimit = StudioSiteContext.PageSize,
                        RequestOffset = offset,
                    }, cancellationToken: ct), ct);
                    return ((IReadOnlyList<VisitWithWaitlistInfo>?)r.Visits, r.PaginationResponse);
                });
                var visit = visits.FirstOrDefault(v => v.ClassId == b.ClassId && v.WaitlistInfo?.WaitlistId is null);
                present = visit is not null;
                visitId = visit?.Id;
            }
            else
            {
                var start = b.StartTime ?? _time.GetUtcNow();
                var day = DateOnly.FromDateTime(start.DateTime);
                var (appts, _, _) = await StudioSiteContext.WalkAsync(async offset =>
                {
                    var r = await _gw.ReadAsync(token => _gw.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
                    {
                        SiteId = _gw.SiteId,
                        Authorization = token,
                        RequestClientId = b.MindbodyClientId,
                        RequestStartDate = StudioSiteContext.DayMarker(day.AddDays(-1), zone),
                        RequestEndDate = StudioSiteContext.DayMarker(day.AddDays(1), zone),
                        RequestLimit = StudioSiteContext.PageSize,
                        RequestOffset = offset,
                    }, cancellationToken: ct), ct);
                    return ((IReadOnlyList<Appointment>?)r.Appointments, r.PaginationResponse);
                });
                // Our own reference first; the studio does not always echo it, so fall back to the same session type at the same wall-clock start.
                var mine = appts.FirstOrDefault(a => (b.AppointmentId is not null && a.Id == b.AppointmentId) || a.PartnerExternalId == b.Id)
                    ?? appts.FirstOrDefault(a => b.AppointmentId is null && a.SessionTypeId == b.SessionTypeId && a.StartDateTime?.DateTime == b.StartTime?.DateTime
                        && !(a.Status is { } s0 && (s0.Is("Cancelled") || s0.Is("LateCancelled"))));
                present = mine is not null && !(mine.Status is { } st && (st.Is("Cancelled") || st.Is("LateCancelled")));
                appointmentId = mine?.Id ?? appointmentId;
            }
        }
        catch (StudioException)
        {
            if (b.Status != StudioBooking.Cancelling) await SetStatusAsync(bookingId, StudioBooking.Unknown);
            return await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == bookingId, ct);
        }

        if (b.Status == StudioBooking.Cancelling)
            return present ? await SetStatusAsync(bookingId, StudioBooking.Booked) : await MarkCancelledAsync(bookingId);

        if (present)
            return await MarkBookedAsync(bookingId, visitId, appointmentId);

        await ReleaseAsync(bookingId); // the studio has no such booking: free the claim so a retry can book
        return null;
    }

    /// <summary>Settles everything left unsettled for longer than the stale window (run by the background sweeper).</summary>
    public async Task SweepAsync(CancellationToken ct)
    {
        var cutoff = _time.GetUtcNow().UtcDateTime - StaleAfter;
        var ids = await _db.StudioBookings.AsNoTracking()
            .Where(b => (b.Status == StudioBooking.Claiming || b.Status == StudioBooking.Unknown || b.Status == StudioBooking.Cancelling) && b.UpdatedUtc < cutoff)
            .Select(b => b.Id).Take(50).ToListAsync(ct);
        foreach (var id in ids)
        {
            try { await SettleAsync(id, ct); }
            catch (StudioException ex) { _logger.LogWarning("Booking {BookingId} could not be settled yet: {Reason}", id, ex.Message); }
        }

        var clientCutoff = _time.GetUtcNow().UtcDateTime - TimeSpan.FromSeconds(60);
        var clients = await _db.StudioClients.AsNoTracking()
            .Where(c => c.Status != StudioClient.Active && c.CreatedUtc < clientCutoff).Select(c => c.UserName).Take(50).ToListAsync(ct);
        foreach (var user in clients)
        {
            try { await _clients.ReconcileAsync(user, ct); }
            catch (StudioException ex) { _logger.LogWarning("Studio client could not be settled yet: {Reason}", ex.Message); }
        }
    }

    // ------------------------------------------------------------ claims & rows

    private async Task<StudioBooking?> FindBookedByClaimAsync(string key, CancellationToken ct)
    {
        var claim = await _db.StudioBookingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == key, ct);
        if (claim is null) return null;
        var b = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == claim.BookingId, ct);
        return b is { Status: StudioBooking.Booked } ? b : null;
    }

    /// <summary>
    /// Writes the claim. Returns null when this request owns it and may call Mindbody, or the winner's booking when
    /// another request already made (or is finishing) the same booking.
    /// </summary>
    private async Task<StudioBooking?> ClaimAsync(StudioBooking booking, CancellationToken ct)
    {
        var started = _time.GetTimestamp();
        while (true)
        {
            var now = _time.GetUtcNow().UtcDateTime;
            booking.CreatedUtc = booking.UpdatedUtc = now;
            _db.ChangeTracker.Clear();
            _db.StudioBookingClaims.Add(new StudioBookingClaim { Key = booking.ClaimKey, BookingId = booking.Id, CreatedUtc = now });
            _db.StudioBookings.Add(booking);
            try
            {
                await _db.SaveChangesAsync(ct);
                return null;
            }
            catch (Exception ex) when (ClaimRefused(ex))
            {
                _db.ChangeTracker.Clear();
            }

            // Someone else holds the claim. Follow it to its end.
            while (true)
            {
                var claim = await _db.StudioBookingClaims.AsNoTracking().FirstOrDefaultAsync(c => c.Key == booking.ClaimKey, ct);
                if (claim is null) break; // released: claim again
                var other = await _db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Id == claim.BookingId, ct);
                if (other is null) break;
                if (other.Status == StudioBooking.Booked) return other;
                if (other.Status == StudioBooking.Cancelled)
                {
                    await ReleaseAsync(other.Id);
                    break;
                }
                if (other.Status == StudioBooking.Cancelling)
                    throw StudioException.Conflict("The earlier booking is being cancelled; try again in a moment.");
                if (other.Status == StudioBooking.Unknown || _time.GetUtcNow().UtcDateTime - other.UpdatedUtc > StaleAfter)
                {
                    var settled = await SettleAsync(other.Id, ct);
                    if (settled is { Status: StudioBooking.Booked }) return settled;
                    break;
                }
                if (_time.GetElapsedTime(started) > WaitBudget)
                    throw StudioException.Unavailable("The same booking is still being processed; please try again.");
                await Task.Delay(400, ct);
            }
        }
    }

    private async Task<StudioBooking> MarkBookedAsync(string id, long? visitId, long? appointmentId)
    {
        _db.ChangeTracker.Clear();
        var b = await _db.StudioBookings.FirstAsync(x => x.Id == id);
        b.Status = StudioBooking.Booked;
        b.VisitId = visitId ?? b.VisitId;
        b.AppointmentId = appointmentId ?? b.AppointmentId;
        b.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
        b.ConcurrencyStamp = Guid.NewGuid();
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Studio booking {BookingId} ({Kind}) is booked", b.Id, b.Kind);
        return b;
    }

    private async Task<StudioBooking> SetStatusAsync(string id, string status)
    {
        _db.ChangeTracker.Clear();
        var b = await _db.StudioBookings.FirstAsync(x => x.Id == id);
        b.Status = status;
        b.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
        b.ConcurrencyStamp = Guid.NewGuid();
        if (status != StudioBooking.Cancelling) await RemoveCancelClaimAsync(id);
        await _db.SaveChangesAsync(CancellationToken.None);
        return b;
    }

    private async Task<StudioBooking> MarkCancelledAsync(string id)
    {
        _db.ChangeTracker.Clear();
        var b = await _db.StudioBookings.FirstAsync(x => x.Id == id);
        b.Status = StudioBooking.Cancelled;
        b.UpdatedUtc = _time.GetUtcNow().UtcDateTime;
        b.ConcurrencyStamp = Guid.NewGuid();
        var claim = await _db.StudioBookingClaims.FirstOrDefaultAsync(c => c.Key == b.ClaimKey && c.BookingId == id);
        if (claim is not null) _db.StudioBookingClaims.Remove(claim); // the shopper may book it again
        await RemoveCancelClaimAsync(id);
        await _db.SaveChangesAsync(CancellationToken.None);
        _logger.LogInformation("Studio booking {BookingId} ({Kind}) is cancelled", b.Id, b.Kind);
        return b;
    }

    /// <summary>The store refused a duplicate primary key (SQL Server: DbUpdateException; the in-memory store throws ArgumentException).</summary>
    private static string CancelKey(string bookingId) => $"cancel:{bookingId}";

    public static bool ClaimRefused(Exception ex) => ex is DbUpdateException or ArgumentException;

    private async Task RemoveCancelClaimAsync(string bookingId)
    {
        var key = CancelKey(bookingId);
        var claim = await _db.StudioBookingClaims.FirstOrDefaultAsync(c => c.Key == key);
        if (claim is not null) _db.StudioBookingClaims.Remove(claim);
    }

    /// <summary>Drops a booking that never happened, with its claim.</summary>
    private async Task ReleaseAsync(string id)
    {
        _db.ChangeTracker.Clear();
        var b = await _db.StudioBookings.FirstOrDefaultAsync(x => x.Id == id);
        if (b is null) return;
        var claim = await _db.StudioBookingClaims.FirstOrDefaultAsync(c => c.Key == b.ClaimKey && c.BookingId == id);
        if (claim is not null) _db.StudioBookingClaims.Remove(claim);
        _db.StudioBookings.Remove(b);
        try { await _db.SaveChangesAsync(CancellationToken.None); }
        catch (DbUpdateException) { _db.ChangeTracker.Clear(); }
    }

    public static BookingDto ToDto(StudioBooking b) => new()
    {
        BookingId = b.Id,
        Kind = b.Kind,
        Status = b.Status,
        ClassId = b.ClassId,
        SessionTypeId = b.SessionTypeId,
        LocationId = b.LocationId,
        StartTime = b.StartTime,
        EndTime = b.EndTime,
    };
}
