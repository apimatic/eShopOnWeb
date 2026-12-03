using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public class StudioClassBookingRequest : StudioClientDetails
{
    public int? ClassId { get; set; }
}

public class StudioAppointmentBookingRequest : StudioClientDetails
{
    public int? SessionTypeId { get; set; }
    public string? StartTime { get; set; }
    public long? StaffId { get; set; }
    public int? LocationId { get; set; }
}

public class StudioAdminClassBookingRequest
{
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

public record StudioBookingDto(long BookingId, string Kind, string Status, int? ClassId, int? SessionTypeId,
    long? StaffId, int? LocationId, string? StartTime, string? EndTime);

/// <summary>Books and cancels classes and one-to-one sessions for a studio client.</summary>
public sealed class StudioBookingService
{
    private static readonly TimeSpan InFlightWindow = TimeSpan.FromSeconds(60);
    private const int LookAheadDays = 400;

    private readonly StudioGateway _gw;
    private readonly StudioClientService _clients;
    private readonly CatalogContext _db;
    private readonly ILogger<StudioBookingService> _logger;
    private readonly TimeProvider _time;

    public StudioBookingService(StudioGateway gateway, StudioClientService clients, CatalogContext db,
        ILogger<StudioBookingService> logger, TimeProvider? time = null)
    {
        _gw = gateway;
        _clients = clients;
        _db = db;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    private static DateTimeOffset NoonUtc(DateOnly d) => new(d.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);

    // ---- claims ------------------------------------------------------------------------------------------------

    private enum ClaimResult { Mine, Recover, Done }

    /// <summary>
    /// Claim (user, kind, target) before Mindbody is called. The primary key refuses a second claim, so a retried
    /// request is stopped here. <c>Done</c>: already booked, answer with the stored result. <c>Recover</c>: an earlier
    /// attempt ended without a result; the caller settles it with Mindbody before writing.
    /// </summary>
    private async Task<(ClaimResult Result, StudioBookingClaim Claim)> Claim(string user, string kind, string target,
        string? ownerClientId, CancellationToken ct)
    {
        var key = StudioClientService.Normalise(user);
        for (var round = 0; round < 25; round++)
        {
            var claim = new StudioBookingClaim
            {
                UserName = key, Kind = kind, TargetKey = target, State = StudioBookingClaim.PENDING,
                OwnerClientId = ownerClientId, CreatedAt = _time.GetUtcNow(), UpdatedAt = _time.GetUtcNow(),
            };
            _db.StudioBookingClaims.Add(claim);
            try
            {
                await _db.SaveChangesAsync(ct);
                return (ClaimResult.Mine, claim);
            }
            catch (Exception ex) when (ex is DbUpdateException or ArgumentException) // key refused (the in-memory store raises ArgumentException)
            {
                _db.Entry(claim).State = EntityState.Detached;
            }

            var existing = await _db.StudioBookingClaims.FirstOrDefaultAsync(
                c => c.UserName == key && c.Kind == kind && c.TargetKey == target, ct);
            if (existing is null) continue; // released in the meantime
            if (existing.State == StudioBookingClaim.BOOKED && existing.OwnerClientId == ownerClientId)
                return (ClaimResult.Done, existing);

            var fresh = _time.GetUtcNow() - existing.UpdatedAt < InFlightWindow;
            if (existing.State == StudioBookingClaim.PENDING && fresh)
            {
                await Task.Delay(500, ct); // a concurrent request is booking this right now
                _db.Entry(existing).State = EntityState.Detached;
                continue;
            }

            // Cancelled earlier (book again), stale Pending (recover), or Booked for an older client id: take it over.
            var recover = existing.State == StudioBookingClaim.PENDING;
            existing.State = StudioBookingClaim.PENDING;
            existing.OwnerClientId = ownerClientId;
            existing.MindbodyBookingId = null;
            existing.UpdatedAt = _time.GetUtcNow();
            try
            {
                await _db.SaveChangesAsync(ct);
                return (recover ? ClaimResult.Recover : ClaimResult.Mine, existing);
            }
            catch (DbUpdateConcurrencyException)
            {
                _db.Entry(existing).State = EntityState.Detached; // someone else took it over first
            }
        }
        throw StudioException.Conflict("This booking is already being processed; try again shortly.");
    }

    private async Task Release(StudioBookingClaim claim, CancellationToken ct)
    {
        try
        {
            _db.StudioBookingClaims.Remove(claim);
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release booking claim {Kind}/{Target}", claim.Kind, claim.TargetKey);
        }
    }

    private async Task SetState(StudioBookingClaim claim, string state, long? bookingId, CancellationToken ct)
    {
        claim.State = state;
        if (bookingId is not null) claim.MindbodyBookingId = bookingId;
        claim.UpdatedAt = _time.GetUtcNow();
        await _db.SaveChangesAsync(ct);
    }

    // ---- classes -----------------------------------------------------------------------------------------------

    /// <param name="shopperView">True: only a class a shopper can attend. False (front desk): any class in the timetable.</param>
    private async Task<Class> FindClass(int classId, string clientId, bool shopperView, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = SiteTime.Today(zone, _time);
        var res = await _gw.Read((auth, ro, c) => _gw.Client.ClassApi.GetClasses(new MindbodyPublicApi.Requests.ClassApi.GetClassesOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = auth,
            RequestClassIds = new[] { classId },
            RequestStartDateTime = NoonUtc(today.AddDays(-1)),
            RequestEndDateTime = NoonUtc(today.AddDays(LookAheadDays)),
            RequestHideCanceledClasses = shopperView ? true : null,
            RequestSchedulingWindow = shopperView ? true : null,
            RequestClientId = clientId,
            RequestLimit = 10,
        }, ro, c), ct);

        var cls = res.Classes?.FirstOrDefault(x => x.Id == classId);
        if (cls is null || cls.IsCanceled == true || (shopperView && cls.Active == false))
            throw StudioException.NotFound($"Class {classId} was not found or cannot be booked.");
        if (cls.StartDateTime is { } s && cls.EndDateTime is { } e &&
            SiteTime.FromProvider(e, zone) <= _time.GetUtcNow())
            throw StudioException.Conflict("That class is already over.");
        return cls;
    }

    public async Task<StudioBookingDto> BookClass(string user, StudioClassBookingRequest req, CancellationToken ct)
    {
        if (req.ClassId is not int classId || classId <= 0) throw StudioException.BadRequest("'classId' is required.");
        var client = await _clients.Resolve(user, req, create: true, ct);
        return await BookClassFor(user, client, classId, shopperView: true, ct);
    }

    public async Task<StudioBookingDto> BookClassAsAdmin(StudioAdminClassBookingRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Shopper)) throw StudioException.BadRequest("'shopper' is required.");
        if (req.ClassId is not int classId || classId <= 0) throw StudioException.BadRequest("'classId' is required.");
        var client = await _clients.Resolve(req.Shopper!.Trim(), null, create: false, ct);
        return await BookClassFor(req.Shopper!.Trim(), client, classId, shopperView: false, ct);
    }

    private async Task<StudioBookingDto> BookClassFor(string user, StudioClient client, int classId, bool shopperView, CancellationToken ct)
    {
        var zone = await _gw.SiteTimeZone(ct);
        var (state, claim) = await Claim(user, StudioBookingClaim.KIND_CLASS, classId.ToString(CultureInfo.InvariantCulture), client.ClientId, ct);

        if (state == ClaimResult.Done)
            return await StoredClassBooking(claim, classId, zone, ct);

        Class cls;
        try
        {
            cls = await FindClass(classId, client.ClientId, shopperView, zone, ct);
        }
        catch
        {
            await Release(claim, ct);
            throw;
        }
        var start = SiteTime.FromProvider(cls.StartDateTime!.Value, zone);
        var end = cls.EndDateTime is { } e ? SiteTime.FromProvider(e, zone) : start;

        // IsAvailable is false for this client when the class is full, or when the client is already in it.
        if (cls.IsAvailable == false && cls.IsWaitlistAvailable != true)
        {
            var already = await FindVisit(client.ClientId, classId, start, zone, ct);
            if (already?.Id is long aid)
            {
                await SetState(claim, StudioBookingClaim.BOOKED, aid, ct);
                return ClassDto(aid, classId, start, end);
            }
            if (shopperView)
            {
                await Release(claim, ct);
                throw StudioException.Conflict("That class is full.");
            }
        }

        if (state == ClaimResult.Recover)
        {
            // An earlier attempt may have booked this: settle that with Mindbody before writing again.
            var prior = await FindVisit(client.ClientId, classId, start, zone, ct);
            if (prior?.Id is long pid)
            {
                await SetState(claim, StudioBookingClaim.BOOKED, pid, ct);
                return ClassDto(pid, classId, start, end);
            }
        }

        try
        {
            var res = await _gw.Write((auth, ro, c) => _gw.Client.ClassApi.AddClientToClass(new MindbodyPublicApi.Requests.ClassApi.AddClientToClassOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = auth,
                Body = new AddClientToClassRequest { ClientId = client.ClientId, ClassId = classId, SendEmail = false },
            }, ro, c), ct);

            var visitId = res.Visit?.Id;
            if (visitId is null)
            {
                var found = await FindVisit(client.ClientId, classId, start, zone, ct);
                visitId = found?.Id;
            }
            if (visitId is null)
            {
                await Release(claim, ct);
                throw StudioException.Unprocessable("The studio did not confirm the booking.");
            }
            await SetState(claim, StudioBookingClaim.BOOKED, visitId, ct);
            _logger.LogInformation("Booked class {ClassId} as visit {VisitId}", classId, visitId);
            return ClassDto(visitId.Value, classId, start, end);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            // The connection failed after Mindbody may have acted: re-read the client's visits for this class.
            Visit? found = null;
            try { found = await FindVisit(client.ClientId, classId, start, zone, ct); }
            catch (StudioException) { /* still unknown; the claim stays Pending for the next attempt */ }
            if (found?.Id is long vid)
            {
                await SetState(claim, StudioBookingClaim.BOOKED, vid, ct);
                return ClassDto(vid, classId, start, end);
            }
            throw;
        }
        catch (StudioException)
        {
            await Release(claim, ct); // Mindbody refused: nothing was booked
            throw;
        }
    }

    private async Task<StudioBookingDto> StoredClassBooking(StudioBookingClaim claim, int classId, TimeZoneInfo zone, CancellationToken ct)
    {
        string? s = null, e = null;
        try
        {
            var found = await FindClassLoose(classId, zone, ct);
            if (found?.StartDateTime is { } sd) s = SiteTime.Iso(SiteTime.FromProvider(sd, zone));
            if (found?.EndDateTime is { } ed) e = SiteTime.Iso(SiteTime.FromProvider(ed, zone));
        }
        catch (StudioException) { /* times are best effort on a replay */ }
        return new StudioBookingDto(claim.MindbodyBookingId ?? 0, "class", "booked", classId, null, null, null, s, e);
    }

    private async Task<Class?> FindClassLoose(int classId, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = SiteTime.Today(zone, _time);
        var res = await _gw.Read((auth, ro, c) => _gw.Client.ClassApi.GetClasses(new MindbodyPublicApi.Requests.ClassApi.GetClassesOperationRequest
        {
            SiteId = _gw.SiteId, Authorization = auth, RequestClassIds = new[] { classId },
            RequestStartDateTime = NoonUtc(today.AddDays(-30)), RequestEndDateTime = NoonUtc(today.AddDays(LookAheadDays)), RequestLimit = 10,
        }, ro, c), ct);
        return res.Classes?.FirstOrDefault(x => x.Id == classId);
    }

    private StudioBookingDto ClassDto(long bookingId, int classId, DateTimeOffset start, DateTimeOffset end) =>
        new(bookingId, "class", "booked", classId, null, null, null, SiteTime.Iso(start), SiteTime.Iso(end));

    private async Task<List<Visit>> Visits(string clientId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var (items, truncated, _) = await _gw.Page<Visit>(async (offset, limit) =>
        {
            var r = await _gw.Read((auth, ro, c) => _gw.Client.ClientApi.GetClientVisits(new MindbodyPublicApi.Requests.ClientApi.GetClientVisitsOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = auth, RequestClientId = clientId,
                RequestStartDate = NoonUtc(from), RequestEndDate = NoonUtc(to), RequestLimit = limit, RequestOffset = offset,
            }, ro, c), ct);
            return (r.Visits, r.PaginationResponse);
        });
        if (truncated) throw new StudioException(503, "The client's bookings could not be read completely.");
        return items;
    }

    private static bool IsActive(Visit v) => v.LateCancelled != true && v.Action?.ToString() != "Removed";

    private async Task<Visit?> FindVisit(string clientId, int classId, DateTimeOffset classStart, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(classStart.DateTime);
        var visits = await Visits(clientId, day.AddDays(-1), day.AddDays(1), ct);
        return visits.FirstOrDefault(v => v.ClassId == classId && IsActive(v));
    }

    // ---- appointments ------------------------------------------------------------------------------------------

    private static bool TryInstant(string? text, out DateTimeOffset instant)
    {
        instant = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        text = text.Trim();
        // The mobile app always sends an offset; a time without one is ambiguous and refused.
        if (!Regex.IsMatch(text, @"(Z|[+-]\d{2}:?\d{2})$", RegexOptions.IgnoreCase)) return false;
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out instant);
    }

    public async Task<StudioBookingDto> BookAppointment(string user, StudioAppointmentBookingRequest req, CancellationToken ct)
    {
        if (req.SessionTypeId is not int typeId) throw StudioException.BadRequest("'sessionTypeId' is required.");
        if (!TryInstant(req.StartTime, out var startInstant))
            throw StudioException.BadRequest("'startTime' is required: an ISO-8601 date-time with its UTC offset.");
        var zone = await _gw.SiteTimeZone(ct);
        var type = (await _gw.SessionTypes(ct)).FirstOrDefault(t => t.Id == typeId)
                   ?? throw StudioException.NotFound($"Session type {typeId} is not offered by the studio.");
        if (startInstant <= _time.GetUtcNow()) throw StudioException.Conflict("That time has already passed.");

        var client = await _clients.Resolve(user, req, create: true, ct);

        var localStart = TimeZoneInfo.ConvertTime(startInstant, zone);
        var wall = localStart.DateTime;
        var day = DateOnly.FromDateTime(wall);
        var items = await _gw.Read((auth, ro, c) => _gw.Client.AppointmentApi.GetBookableItems(new MindbodyPublicApi.Requests.AppointmentApi.GetBookableItemsOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = auth,
            RequestSessionTypeIds = new[] { typeId },
            RequestStartDate = NoonUtc(day),
            RequestEndDate = NoonUtc(day),
            RequestStaffIds = req.StaffId is long sid ? new[] { sid } : null,
            RequestLocationIds = req.LocationId is int lid ? new[] { lid } : null,
            RequestLimit = 100,
        }, ro, c), ct);

        var match = (items.Availabilities ?? Array.Empty<Availability>()).FirstOrDefault(a =>
            a.StartDateTime is { } s && SiteTime.FromProvider(s, zone) <= startInstant &&
            (a.BookableEndDateTime ?? a.EndDateTime) is { } e && startInstant <= SiteTime.FromProvider(e, zone) &&
            a.Staff?.Id is not null && a.Location?.Id is not null);
        if (match is null)
            throw StudioException.Conflict("That time is not available for this session type.");

        var staffId = match.Staff!.Id!.Value;
        var locationId = match.Location!.Id!.Value;
        var minutes = type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : 60;
        var endInstant = startInstant.AddMinutes(minutes);

        var target = $"{typeId}|{staffId}|{startInstant.UtcDateTime:yyyyMMddTHHmmssZ}";
        var (state, claim) = await Claim(user, StudioBookingClaim.KIND_APPOINTMENT, target, client.ClientId, ct);
        StudioBookingDto Dto(long id) => new(id, "appointment", "booked", null, typeId, staffId, locationId,
            SiteTime.Iso(TimeZoneInfo.ConvertTime(startInstant, zone)), SiteTime.Iso(TimeZoneInfo.ConvertTime(endInstant, zone)));

        if (state == ClaimResult.Done) return Dto(claim.MindbodyBookingId ?? 0);

        if (state == ClaimResult.Recover)
        {
            var prior = await FindAppointment(client.ClientId, null, typeId, staffId, startInstant, zone, ct);
            if (prior?.Id is long pid)
            {
                await SetState(claim, StudioBookingClaim.BOOKED, pid, ct);
                return Dto(pid);
            }
        }

        try
        {
            var res = await _gw.Write((auth, ro, c) => _gw.Client.AppointmentApi.AddAppointment(new MindbodyPublicApi.Requests.AppointmentApi.AddAppointmentOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = auth,
                Body = new AddAppointmentRequest
                {
                    ClientId = client.ClientId,
                    LocationId = locationId,
                    SessionTypeId = typeId,
                    StaffId = staffId,
                    StartDateTime = new DateTimeOffset(wall, TimeSpan.Zero), // Mindbody reads the site-local wall clock
                    SendEmail = false,
                },
            }, ro, c), ct);

            var id = res.Appointment?.Id;
            if (id is null)
            {
                var found = await FindAppointment(client.ClientId, null, typeId, staffId, startInstant, zone, ct);
                id = found?.Id;
            }
            if (id is null)
            {
                await Release(claim, ct);
                throw StudioException.Unprocessable("The studio did not confirm the booking.");
            }
            await SetState(claim, StudioBookingClaim.BOOKED, id, ct);
            _logger.LogInformation("Booked appointment {AppointmentId}", id);
            return Dto(id.Value);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            Appointment? found = null;
            try { found = await FindAppointment(client.ClientId, null, typeId, staffId, startInstant, zone, ct); }
            catch (StudioException) { /* still unknown; the claim stays Pending */ }
            if (found?.Id is long fid)
            {
                await SetState(claim, StudioBookingClaim.BOOKED, fid, ct);
                return Dto(fid);
            }
            throw;
        }
        catch (StudioException)
        {
            await Release(claim, ct);
            throw;
        }
    }

    private static bool IsLive(Appointment a) =>
        a.Status?.ToString() is not ("Cancelled" or "LateCancelled");

    private async Task<List<Appointment>> Appointments(string clientId, DateOnly from, DateOnly to, long? appointmentId, CancellationToken ct)
    {
        var (items, truncated, _) = await _gw.Page<Appointment>(async (offset, limit) =>
        {
            var r = await _gw.Read((auth, ro, c) => _gw.Client.AppointmentApi.GetStaffAppointments(new MindbodyPublicApi.Requests.AppointmentApi.GetStaffAppointmentsOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = auth, RequestClientId = clientId,
                RequestStartDate = NoonUtc(from), RequestEndDate = NoonUtc(to),
                RequestLimit = limit, RequestOffset = offset,
            }, ro, c), ct);
            return (r.Appointments, r.PaginationResponse);
        });
        if (truncated) throw new StudioException(503, "The client's appointments could not be read completely.");
        return items;
    }

    private async Task<Appointment?> FindAppointment(string clientId, long? id, int typeId, long staffId, DateTimeOffset start,
        TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(start, zone).DateTime);
        var list = await Appointments(clientId, day.AddDays(-1), day.AddDays(1), id, ct);
        return list.FirstOrDefault(a => a.ClientId == clientId && IsLive(a) && a.SessionTypeId == typeId && a.StaffId == staffId &&
                                        a.StartDateTime is { } s && SiteTime.FromProvider(s, zone) == start);
    }

    // ---- cancel ------------------------------------------------------------------------------------------------

    public record CancelResult(long BookingId, string Kind, string Status);

    public async Task<CancelResult> CancelClassBooking(string user, long bookingId, CancellationToken ct)
    {
        var client = await _clients.Resolve(user, null, create: false, ct); // 404 when the shopper is not a studio client
        var zone = await _gw.SiteTimeZone(ct);
        var today = SiteTime.Today(zone, _time);
        var visits = await Visits(client.ClientId, today.AddDays(-1), today.AddDays(LookAheadDays), ct);
        var visit = visits.FirstOrDefault(v => v.Id == bookingId && v.ClientId == client.ClientId);

        if (visit is null)
        {
            // Not listed: a repeated cancel of a booking the app already cancelled is a success, anything else is not theirs.
            if (await WasCancelled(user, StudioBookingClaim.KIND_CLASS, bookingId, client.ClientId, ct))
                return new CancelResult(bookingId, "class", "cancelled");
            throw StudioException.NotFound("Booking not found.");
        }
        if (!IsActive(visit))
        {
            await MarkCancelled(user, StudioBookingClaim.KIND_CLASS, bookingId, client.ClientId, ct);
            return new CancelResult(bookingId, "class", "cancelled");
        }
        if (visit.ClassId is not int classId) throw StudioException.Unprocessable("The booking has no class.");
        if (bookingId is > int.MaxValue or < 0) throw StudioException.BadRequest("Invalid booking id.");

        try
        {
            await _gw.Write((auth, ro, c) => _gw.Client.ClassApi.RemoveClientFromClass(new MindbodyPublicApi.Requests.ClassApi.RemoveClientFromClassOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = auth,
                Body = new RemoveClientFromClassRequest
                {
                    ClientId = client.ClientId, ClassId = classId, VisitId = (int)bookingId, SendEmail = false,
                },
            }, ro, c), ct);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            // The connection failed after Mindbody may have acted: look at the booking again.
            var again = (await Visits(client.ClientId, today.AddDays(-1), today.AddDays(LookAheadDays), ct))
                .FirstOrDefault(v => v.Id == bookingId);
            if (again is not null && IsActive(again)) throw;
        }
        await MarkCancelled(user, StudioBookingClaim.KIND_CLASS, bookingId, client.ClientId, ct);
        return new CancelResult(bookingId, "class", "cancelled");
    }

    public async Task<CancelResult> CancelAppointmentBooking(string user, long bookingId, CancellationToken ct)
    {
        var client = await _clients.Resolve(user, null, create: false, ct); // 404 when the shopper is not a studio client
        var zone = await _gw.SiteTimeZone(ct);
        var today = SiteTime.Today(zone, _time);
        var list = await Appointments(client.ClientId, today.AddDays(-1), today.AddDays(LookAheadDays), bookingId, ct);
        var appt = list.FirstOrDefault(a => a.Id == bookingId && a.ClientId == client.ClientId);

        if (appt is null)
        {
            if (await WasCancelled(user, StudioBookingClaim.KIND_APPOINTMENT, bookingId, client.ClientId, ct))
                return new CancelResult(bookingId, "appointment", "cancelled");
            throw StudioException.NotFound("Booking not found.");
        }
        if (!IsLive(appt))
        {
            await MarkCancelled(user, StudioBookingClaim.KIND_APPOINTMENT, bookingId, client.ClientId, ct);
            return new CancelResult(bookingId, "appointment", "cancelled");
        }

        try
        {
            await _gw.Write((auth, ro, c) => _gw.Client.AppointmentApi.UpdateAppointment(new MindbodyPublicApi.Requests.AppointmentApi.UpdateAppointmentOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = auth,
                Body = new UpdateAppointmentRequest { AppointmentId = bookingId, Execute = "cancel", SendEmail = false },
            }, ro, c), ct);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            var again = (await Appointments(client.ClientId, today.AddDays(-1), today.AddDays(LookAheadDays), bookingId, ct))
                .FirstOrDefault(a => a.Id == bookingId);
            if (again is not null && IsLive(again)) throw;
        }
        await MarkCancelled(user, StudioBookingClaim.KIND_APPOINTMENT, bookingId, client.ClientId, ct);
        return new CancelResult(bookingId, "appointment", "cancelled");
    }

    private async Task<bool> WasCancelled(string user, string kind, long bookingId, string clientId, CancellationToken ct)
    {
        var key = StudioClientService.Normalise(user);
        return await _db.StudioBookingClaims.AsNoTracking().AnyAsync(c =>
            c.UserName == key && c.Kind == kind && c.MindbodyBookingId == bookingId &&
            c.State == StudioBookingClaim.CANCELLED && c.OwnerClientId == clientId, ct);
    }

    /// <summary>
    /// Remember that a booking was cancelled, so a repeated cancel (the app resends when it hears nothing) is answered
    /// with success. A booking the app did not make has no claim row: a cancelled record is added for it.
    /// </summary>
    private async Task MarkCancelled(string user, string kind, long bookingId, string clientId, CancellationToken ct)
    {
        var key = StudioClientService.Normalise(user);
        var claim = await _db.StudioBookingClaims.FirstOrDefaultAsync(c =>
            c.UserName == key && c.Kind == kind && c.MindbodyBookingId == bookingId, ct);
        try
        {
            if (claim is not null)
            {
                await SetState(claim, StudioBookingClaim.CANCELLED, null, ct);
                return;
            }
            _db.StudioBookingClaims.Add(new StudioBookingClaim
            {
                UserName = key, Kind = kind, TargetKey = "cancelled:" + bookingId.ToString(CultureInfo.InvariantCulture),
                State = StudioBookingClaim.CANCELLED, MindbodyBookingId = bookingId, OwnerClientId = clientId,
                CreatedAt = _time.GetUtcNow(), UpdatedAt = _time.GetUtcNow(),
            });
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or ArgumentException)
        {
            // A concurrent request recorded it already.
        }
    }
}
