using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.Studio;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public record ClassDto(int Id, string? Name, string StartTime, string EndTime, int? LocationId, string? LocationName,
    string? Instructor, int? SpotsLeft);

public record SlotDto(string StartTime, string EndTime);

public record BookingDto(long BookingId, string Kind, string StartTime, string EndTime);

public record CancelDto(long BookingId, string Status);

public record ClientIdDto(string ClientId);

public record TrainerDto(long? Id, string? FirstName, string? LastName, string? Name, string? DisplayName, string? Email,
    string? MobilePhone, string? HomePhone, string? WorkPhone, string? Address, string? City, string? State,
    string? PostalCode, string? Country, string? Bio, string? ImageUrl, bool? Active, bool? AppointmentInstructor,
    bool? ClassTeacher);

/// <summary>The details the studio asks of every new client; required with a shopper's first booking.</summary>
public class StudioClientDetails
{
    public int? HomeLocationId { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Address { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? PostalCode { get; set; }
    public string? BirthDate { get; set; }
    public string? MobilePhone { get; set; }
    public string? ReferredBy { get; set; }
}

public class ClassBookingRequest : StudioClientDetails
{
    public int? ClassId { get; set; }
}

public class AppointmentBookingRequest : StudioClientDetails
{
    public int? SessionTypeId { get; set; }
    public int? LocationId { get; set; }
    public DateTimeOffset? StartTime { get; set; }
    public long? StaffId { get; set; }
}

public class AdminClassBookingRequest
{
    public string? Shopper { get; set; }
    public int? ClassId { get; set; }
}

public sealed class StudioService
{
    private const int PageSize = 200;
    private const int MaxPages = 20;
    private const int ClassLookAheadDays = 92;
    private const int MaxSlotDays = 366;

    private readonly StudioGateway _g;
    private readonly StudioClaims _claims;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<StudioService> _logger;

    public StudioService(StudioGateway gateway, StudioClaims claims, IServiceScopeFactory scopes, ILogger<StudioService> logger)
    {
        _g = gateway;
        _claims = claims;
        _scopes = scopes;
        _logger = logger;
    }

    // ───────────────────────── 1. Classes ─────────────────────────

    public async Task<IReadOnlyList<ClassDto>> ListClassesAsync(string? userName, DateOnly? from, DateOnly? to, CancellationToken requestAborted)
    {
        using var call = new StudioCall(requestAborted);
        var zone = await _g.Read(call, ct => _g.Clock.GetZoneAsync(ct));
        var today = await _g.Read(call, ct => _g.Clock.TodayAsync(ct));
        var first = from ?? today;
        var last = to ?? (from.HasValue ? first.AddDays(7) : today.AddDays(7));
        if (last < first) throw new StudioException(400, "'to' must not be before 'from'.");
        if (last.DayNumber - first.DayNumber > 31) throw new StudioException(400, "The range may span at most 31 days.");

        var clientId = userName == null ? null : (await FindLocalClientAsync(userName))?.MindbodyClientId;
        var now = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone);
        var result = new List<ClassDto>();
        var offset = 0;
        for (var page = 0; ; page++)
        {
            if (page >= MaxPages)
                throw new StudioException(400, "Too many classes in this range; narrow 'from' and 'to'.");
            var offsetNow = offset;
            var r = await _g.Staff(call, (token, ct) => _g.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _g.SiteId,
                Authorization = token,
                RequestStartDateTime = DayStart(first),
                RequestEndDateTime = DayStart(last.AddDays(1)),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestClientId = clientId,
                RequestLimit = PageSize,
                RequestOffset = offsetNow
            }, cancellationToken: ct));

            var items = r.Classes ?? [];
            foreach (var c in items)
            {
                if (c.Id == null || c.StartDateTime == null || c.EndDateTime == null) continue;
                var start = StudioSiteClock.FromWallClock(c.StartDateTime.Value.DateTime, zone);
                var end = StudioSiteClock.FromWallClock(c.EndDateTime.Value.DateTime, zone);
                var day = DateOnly.FromDateTime(start.DateTime);
                if (day < first || day > last) continue;
                if (!CanAttend(c, clientId != null) || end <= now) continue;
                result.Add(new ClassDto(c.Id.Value, c.ClassDescription?.Name, StudioSiteClock.Iso(start), StudioSiteClock.Iso(end),
                    c.Location?.Id, c.Location?.Name, c.Staff?.Name ?? c.Staff?.DisplayName,
                    c.MaxCapacity is { } cap ? Math.Max(0, cap - (c.TotalBooked ?? 0)) : null));
            }

            offset += Math.Max(r.PaginationResponse?.PageSize ?? items.Count, 0);
            if (items.Count == 0 || offset >= (r.PaginationResponse?.TotalResults ?? 0)) break;
        }

        return result.OrderBy(c => c.StartTime, StringComparer.Ordinal).ToList();
    }

    private static bool CanAttend(Class c, bool clientKnown)
    {
        if (c.IsCanceled == true || c.Active == false) return false;
        if (clientKnown && c.IsAvailable == false) return false;
        return !IsFull(c, includeWebCapacity: true);
    }

    private static bool IsFull(Class c, bool includeWebCapacity) =>
        (c.MaxCapacity is { } max && (c.TotalBooked ?? 0) >= max)
        || (includeWebCapacity && c.WebCapacity is > 0 && (c.WebBooked ?? 0) >= c.WebCapacity);

    // ───────────────────────── 2. Session times ─────────────────────────

    public async Task<IReadOnlyList<SlotDto>> ListSlotsAsync(int? sessionTypeId, DateOnly? from, DateOnly? to, CancellationToken requestAborted)
    {
        if (sessionTypeId is null or <= 0) throw new StudioException(400, "'sessionTypeId' is required.");
        if (from is null || to is null) throw new StudioException(400, "'from' and 'to' are required.");
        if (to < from) throw new StudioException(400, "'to' must not be before 'from'.");
        if (to.Value.DayNumber - from.Value.DayNumber >= MaxSlotDays) throw new StudioException(400, $"The range may span at most {MaxSlotDays} days.");

        using var call = new StudioCall(requestAborted);
        var zone = await _g.Read(call, ct => _g.Clock.GetZoneAsync(ct));
        var type = await FindSessionTypeAsync(call, sessionTypeId.Value);
        var minutes = type.DefaultTimeLength ?? type.StaffTimeLength ?? 60;
        var times = await ActiveTimesAsync(call, sessionTypeId.Value);

        var slots = new List<SlotDto>();
        for (var d = from.Value; d <= to.Value; d = d.AddDays(1))
        {
            foreach (var t in times)
            {
                var start = StudioSiteClock.FromWallClock(d.ToDateTime(TimeOnly.FromTimeSpan(t)), zone);
                slots.Add(new SlotDto(StudioSiteClock.Iso(start), StudioSiteClock.Iso(start.AddMinutes(minutes))));
            }
        }
        return slots;
    }

    private async Task<SessionType> FindSessionTypeAsync(StudioCall call, int id)
    {
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var offsetNow = offset;
            var r = await _g.Staff(call, (token, ct) => _g.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _g.SiteId, Authorization = token,
                RequestLimit = PageSize,
                RequestOffset = offsetNow
            }, cancellationToken: ct));
            var items = r.SessionTypes ?? [];
            var hit = items.FirstOrDefault(s => s.Id == id);
            if (hit != null)
                return hit.Type != null && !hit.Type.Equals(Type1.Appointment)
                    ? throw new StudioException(422, "That session type is not a one-to-one session.")
                    : hit;
            offset += Math.Max(r.PaginationResponse?.PageSize ?? items.Count, 0);
            if (items.Count == 0 || offset >= (r.PaginationResponse?.TotalResults ?? 0))
                throw new StudioException(404, "Unknown session type.");
        }
        throw new StudioException(502, "The studio returned too many session types.");
    }

    /// <summary>The times of day a session of this type can start (business hours for that type, no trainer needed).</summary>
    private async Task<List<TimeSpan>> ActiveTimesAsync(StudioCall call, int sessionTypeId)
    {
        var r = await _g.Staff(call, (token, ct) => _g.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = _g.SiteId, Authorization = token,
            RequestSessionTypeIds = new[] { sessionTypeId }
        }, cancellationToken: ct));
        var raw = r.SessionTypeActiveSessionTimes?.FirstOrDefault(x => x.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                  ?? r.ActiveSessionTimes ?? [];
        var times = new List<TimeSpan>();
        foreach (var s in raw)
        {
            if (TimeSpan.TryParse(s, out var ts) && ts >= TimeSpan.Zero && ts < TimeSpan.FromDays(1))
                times.Add(ts);
            else if (DateTime.TryParse(s, out var dt))
                times.Add(dt.TimeOfDay);
            else
                throw new StudioException(502, "The studio returned session times that could not be read.");
        }
        return times.Distinct().OrderBy(t => t).ToList();
    }

    // ───────────────────────── 3. Book ─────────────────────────

    public async Task<BookingDto> BookClassAsync(string userName, ClassBookingRequest req, CancellationToken requestAborted)
    {
        if (req.ClassId is null or <= 0) throw new StudioException(400, "'classId' is required.");
        using var call = new StudioCall(requestAborted);
        // an identical request that already succeeded (the app retries when it got no answer): same success
        var done = await _claims.TryGetDoneAsync<BookingDto>(ClassClaimKey(userName, req.ClassId.Value), call.Ct);
        if (done != null) return done;
        var local = await FindLocalClientAsync(userName);
        var cls = await FindClassAsync(call, req.ClassId.Value, local?.MindbodyClientId);
        if (!CanAttend(cls, local != null) || cls.EndDateTime == null)
            throw new StudioException(409, "That class cannot be booked (cancelled, full or not open for booking).");
        var clientId = await EnsureClientAsync(call, userName, req, local);
        return await BookClassCoreAsync(call, userName, clientId, cls);
    }

    public async Task<BookingDto> AdminBookClassAsync(AdminClassBookingRequest req, CancellationToken requestAborted)
    {
        if (string.IsNullOrWhiteSpace(req.Shopper)) throw new StudioException(400, "'shopper' is required.");
        if (req.ClassId is null or <= 0) throw new StudioException(400, "'classId' is required.");
        var shopper = req.Shopper.Trim();
        using var call = new StudioCall(requestAborted);
        var done = await _claims.TryGetDoneAsync<BookingDto>(ClassClaimKey(shopper, req.ClassId.Value), call.Ct);
        if (done != null) return done;
        var clientId = (await FindLocalClientAsync(shopper))?.MindbodyClientId
                       ?? await FindClientByEmailAsync(call, shopper)
                       ?? throw new StudioException(422, "The shopper has no studio profile; the shopper's first booking creates it.");
        var cls = await FindClassAsync(call, req.ClassId.Value, null);
        if (cls.IsCanceled == true || IsFull(cls, includeWebCapacity: false))
            throw new StudioException(409, "That class cannot be booked (cancelled or full).");
        await SaveLocalClientAsync(shopper, clientId);
        return await BookClassCoreAsync(call, shopper, clientId, cls);
    }

    private async Task<BookingDto> BookClassCoreAsync(StudioCall call, string userName, string clientId, Class cls)
    {
        var zone = await _g.Read(call, ct => _g.Clock.GetZoneAsync(ct));
        var classId = cls.Id!.Value;
        var start = StudioSiteClock.FromWallClock(cls.StartDateTime!.Value.DateTime, zone);
        var end = StudioSiteClock.FromWallClock(cls.EndDateTime!.Value.DateTime, zone);
        var key = ClassClaimKey(userName, classId);

        var dto = await _claims.RunAsync(key, async recovered =>
        {
            if (recovered)
            {
                var existing = await FindClassVisitAsync(call, call.Ct, clientId, classId, start);
                if (existing != null) return await RecordClassBookingAsync(key, userName, clientId, classId, existing.Value, start, end);
            }

            try
            {
                var r = await _g.Staff(call, (token, ct) => _g.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
                {
                    SiteId = _g.SiteId,
                    Authorization = token,
                    Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, RequirePayment = false, SendEmail = false }
                }, StudioGateway.NoRetry, ct), write: true);

                if (r.Visit?.Id is not { } visitId)
                    throw new StudioException(409, "The class is full; no place was booked.");
                return await RecordClassBookingAsync(key, userName, clientId, classId, visitId, start, end);
            }
            catch (StudioUnknownOutcomeException)
            {
                using var window = call.NewReconcileWindow();
                var found = await TryFindClassVisitAsync(call, window.Token, clientId, classId, start);
                if (found != null) return await RecordClassBookingAsync(key, userName, clientId, classId, found.Value, start, end);
                throw;
            }
        }, call.Ct);

        _logger.LogInformation("Class booking {BookingId} for class {ClassId}", dto.BookingId, classId);
        return dto;
    }

    private async Task<BookingDto> RecordClassBookingAsync(string key, string userName, string clientId, int classId, long visitId, DateTimeOffset start, DateTimeOffset end)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var row = await db.StudioBookings.FindAsync("class", visitId);
        if (row == null)
        {
            db.StudioBookings.Add(new StudioBooking
            {
                Kind = "class", BookingId = visitId, OwnerUserName = userName.ToLowerInvariant(), MindbodyClientId = clientId,
                ClassId = classId, StartTime = start, EndTime = end, ClaimKey = key
            });
            await db.SaveChangesAsync();
        }
        return new BookingDto(visitId, "class", StudioSiteClock.Iso(start), StudioSiteClock.Iso(end));
    }

    private async Task<Class> FindClassAsync(StudioCall call, int classId, string? clientId)
    {
        var today = await _g.Read(call, ct => _g.Clock.TodayAsync(ct));
        var r = await _g.Staff(call, (token, ct) => _g.Client.ClassApi.GetClasses(new GetClassesOperationRequest
        {
            SiteId = _g.SiteId,
            Authorization = token,
            RequestClassIds = new[] { classId },
            RequestStartDateTime = DayStart(today),
            RequestEndDateTime = DayStart(today.AddDays(ClassLookAheadDays)),
            RequestClientId = clientId,
            RequestHideCanceledClasses = false,
            RequestLimit = 10
        }, cancellationToken: ct));
        var cls = r.Classes?.FirstOrDefault(c => c.Id == classId);
        if (cls?.StartDateTime == null || cls.EndDateTime == null)
            throw new StudioException(404, "Class not found in the studio timetable.");
        return cls;
    }

    private Task<long?> FindClassVisitAsync(StudioCall call, CancellationToken ct, string clientId, int classId, DateTimeOffset start) =>
        TryFindClassVisitAsync(call, ct, clientId, classId, start, strict: true);

    /// <summary>Re-reads the client's schedule for the class date: the visit id when the client is in the class.</summary>
    private async Task<long?> TryFindClassVisitAsync(StudioCall call, CancellationToken ct, string clientId, int classId, DateTimeOffset start, bool strict = false)
    {
        try
        {
            var day = DateOnly.FromDateTime(start.DateTime);
            var r = await _g.Staff(call, (token, c) => _g.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = _g.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = DayStart(day),
                RequestEndDate = DayStart(day.AddDays(1)),
                RequestLimit = 200
            }, cancellationToken: c), write: false);
            var visit = r.Visits?.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true && v.Id != null);
            return visit?.Id;
        }
        catch (Exception) when (!strict)
        {
            return null; // the re-read failed too: the outcome stays unknown
        }
    }

    public async Task<BookingDto> BookAppointmentAsync(string userName, AppointmentBookingRequest req, CancellationToken requestAborted)
    {
        if (req.SessionTypeId is null or <= 0) throw new StudioException(400, "'sessionTypeId' is required.");
        if (req.LocationId is null or <= 0) throw new StudioException(400, "'locationId' is required.");
        if (req.StartTime is null) throw new StudioException(400, "'startTime' (ISO-8601 with UTC offset) is required.");

        using var call = new StudioCall(requestAborted);
        var done = await _claims.TryGetDoneAsync<BookingDto>(
            AppointmentClaimKey(userName, req.SessionTypeId.Value, req.LocationId.Value, req.StartTime.Value), call.Ct);
        if (done != null) return done; // a retry of a request that already succeeded: same success
        var zone = await _g.Read(call, ct => _g.Clock.GetZoneAsync(ct));
        var startLocal = TimeZoneInfo.ConvertTime(req.StartTime.Value, zone);
        if (startLocal <= TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone))
            throw new StudioException(400, "'startTime' must be in the future.");
        var wall = startLocal.DateTime;
        var typeId = req.SessionTypeId.Value;
        var locationId = req.LocationId.Value;

        var type = await FindSessionTypeAsync(call, typeId);
        await EnsureLocationAsync(call, locationId);
        var times = await ActiveTimesAsync(call, typeId);
        if (!times.Contains(new TimeSpan(wall.Hour, wall.Minute, wall.Second)))
            throw new StudioException(422, "That is not a time a session of this type can start.");

        var staffId = await PickStaffAsync(call, typeId, locationId, wall, req.StaffId);
        var local = await FindLocalClientAsync(userName);
        var clientId = await EnsureClientAsync(call, userName, req, local);

        var minutes = type.DefaultTimeLength ?? type.StaffTimeLength ?? 60;
        var start = StudioSiteClock.FromWallClock(wall, zone);
        var end = start.AddMinutes(minutes);
        var key = AppointmentClaimKey(userName, typeId, locationId, req.StartTime.Value);

        var dto = await _claims.RunAsync(key, async recovered =>
        {
            if (recovered)
            {
                var existing = await TryFindAppointmentAsync(call, call.Ct, clientId, typeId, locationId, wall, strict: true);
                if (existing != null) return await RecordAppointmentAsync(key, userName, clientId, existing.Value, start, end);
            }

            try
            {
                var r = await _g.Staff(call, (token, ct) => _g.Client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
                {
                    SiteId = _g.SiteId,
                    Authorization = token,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = locationId,
                        SessionTypeId = typeId,
                        StaffId = staffId,
                        StartDateTime = new DateTimeOffset(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero),
                        SendEmail = false
                    }
                }, StudioGateway.NoRetry, ct), write: true);

                if (r.Appointment?.Id is not { } id)
                    throw new StudioException(502, "The studio did not confirm the appointment.");
                return await RecordAppointmentAsync(key, userName, clientId, id, start, end);
            }
            catch (StudioUnknownOutcomeException)
            {
                using var window = call.NewReconcileWindow();
                var found = await TryFindAppointmentAsync(call, window.Token, clientId, typeId, locationId, wall);
                if (found != null) return await RecordAppointmentAsync(key, userName, clientId, found.Value, start, end);
                throw;
            }
        }, call.Ct);

        _logger.LogInformation("Appointment booking {BookingId}", dto.BookingId);
        return dto;
    }

    private async Task<BookingDto> RecordAppointmentAsync(string key, string userName, string clientId, long id, DateTimeOffset start, DateTimeOffset end)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        if (await db.StudioBookings.FindAsync("appointment", id) == null)
        {
            db.StudioBookings.Add(new StudioBooking
            {
                Kind = "appointment", BookingId = id, OwnerUserName = userName.ToLowerInvariant(), MindbodyClientId = clientId,
                StartTime = start, EndTime = end, ClaimKey = key
            });
            await db.SaveChangesAsync();
        }
        return new BookingDto(id, "appointment", StudioSiteClock.Iso(start), StudioSiteClock.Iso(end));
    }

    private async Task<long?> TryFindAppointmentAsync(StudioCall call, CancellationToken ct, string clientId, int typeId, int locationId, DateTime wall, bool strict = false)
    {
        try
        {
            var day = DateOnly.FromDateTime(wall);
            var r = await _g.Staff(call, (token, c) => _g.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _g.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = DayStart(day),
                RequestEndDate = DayStart(day.AddDays(1)),
                RequestLimit = 200
            }, cancellationToken: c));
            var hit = r.Appointments?.FirstOrDefault(a => a.Id != null && a.SessionTypeId == typeId && a.LocationId == locationId
                && a.StartDateTime?.DateTime == wall && !IsCancelled(a.Status));
            return hit?.Id;
        }
        catch (Exception) when (!strict)
        {
            return null;
        }
    }

    private static bool IsCancelled(Status? status) =>
        status != null && (status.Equals(Status.Cancelled) || status.Equals(Status.LateCancelled));

    private async Task EnsureLocationAsync(StudioCall call, int locationId)
    {
        var locations = await LoadLocationsAsync(call);
        if (!locations.Any(l => l.Id == locationId))
            throw new StudioException(422, "Unknown studio location.");
    }

    private async Task<List<Location>> LoadLocationsAsync(StudioCall call)
    {
        var all = new List<Location>();
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var offsetNow = offset;
            var r = await _g.Staff(call, (token, ct) => _g.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _g.SiteId, Authorization = token,
                RequestLimit = PageSize,
                RequestOffset = offsetNow
            }, cancellationToken: ct));
            var items = r.Locations ?? [];
            all.AddRange(items);
            offset += Math.Max(r.PaginationResponse?.PageSize ?? items.Count, 0);
            if (items.Count == 0 || offset >= (r.PaginationResponse?.TotalResults ?? 0)) return all;
        }
        throw new StudioException(502, "The studio returned too many locations.");
    }

    private async Task<long> PickStaffAsync(StudioCall call, int typeId, int locationId, DateTime wall, long? requested)
    {
        var day = DateOnly.FromDateTime(wall);
        var candidates = new List<long>();
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var offsetNow = offset;
            var r = await _g.Staff(call, (token, ct) => _g.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _g.SiteId,
                Authorization = token,
                RequestSessionTypeIds = new[] { typeId },
                RequestLocationIds = new[] { locationId },
                RequestStartDate = DayStart(day),
                RequestEndDate = DayStart(day.AddDays(1)),
                RequestLimit = PageSize,
                RequestOffset = offsetNow
            }, cancellationToken: ct));
            var items = r.Availabilities ?? [];
            foreach (var a in items)
            {
                if (a.Staff?.Id is not { } sid || a.StartDateTime == null) continue;
                var from = a.StartDateTime.Value.DateTime;
                var lastStart = (a.BookableEndDateTime ?? a.EndDateTime)?.DateTime ?? from;
                if (wall >= from && wall <= lastStart) candidates.Add(sid);
            }
            offset += Math.Max(r.PaginationResponse?.PageSize ?? items.Count, 0);
            if (items.Count == 0 || offset >= (r.PaginationResponse?.TotalResults ?? 0)) break;
        }

        if (requested is { } want)
            return candidates.Contains(want) ? want : throw new StudioException(409, "That trainer is not free at that time.");
        return candidates.Count > 0 ? candidates[0] : throw new StudioException(409, "No trainer is free at that time.");
    }

    // ───────────────────────── 4. Cancel ─────────────────────────

    public Task<CancelDto> CancelClassBookingAsync(string userName, long bookingId, CancellationToken requestAborted) =>
        CancelAsync("class", userName, bookingId, requestAborted);

    public Task<CancelDto> CancelAppointmentBookingAsync(string userName, long bookingId, CancellationToken requestAborted) =>
        CancelAsync("appointment", userName, bookingId, requestAborted);

    private async Task<CancelDto> CancelAsync(string kind, string userName, long bookingId, CancellationToken requestAborted)
    {
        var booking = await FindBookingAsync(kind, bookingId);
        // same answer for "no such booking" and "somebody else's", so ids cannot be probed
        if (booking == null || booking.OwnerUserName != userName.ToLowerInvariant())
            throw new StudioException(404, "Booking not found.");
        if (booking.Cancelled)
            return new CancelDto(bookingId, "cancelled");

        using var call = new StudioCall(requestAborted);
        var dto = await _claims.RunAsync($"cancel:{kind}:{bookingId}", async recovered =>
        {
            if (recovered && !await StillBookedAsync(call, call.Ct, booking, strict: true))
                return await MarkCancelledAsync(booking);
            try
            {
                if (kind == "class")
                {
                    await _g.Staff(call, (token, ct) => _g.Client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
                    {
                        SiteId = _g.SiteId,
                        Authorization = token,
                        Body = new RemoveClientFromClassRequest
                        {
                            ClassId = booking.ClassId!.Value,
                            ClientId = booking.MindbodyClientId,
                            VisitId = checked((int)booking.BookingId),
                            SendEmail = false
                        }
                    }, StudioGateway.NoRetry, ct), write: true);
                }
                else
                {
                    await _g.Staff(call, (token, ct) => _g.Client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
                    {
                        SiteId = _g.SiteId,
                        Authorization = token,
                        Body = new UpdateAppointmentRequest { AppointmentId = booking.BookingId, Execute = "cancel", SendEmail = false }
                    }, StudioGateway.NoRetry, ct), write: true);
                }
            }
            catch (StudioUnknownOutcomeException)
            {
                using var window = call.NewReconcileWindow();
                if (!await StillBookedAsync(call, window.Token, booking, strict: false) )
                    return await MarkCancelledAsync(booking);
                throw;
            }
            catch (StudioException ex) when (ex.StatusCode is >= 400 and < 500)
            {
                // the studio refused: if the booking is already gone, the work is done
                if (await WasFoundGoneAsync(call, booking))
                    return await MarkCancelledAsync(booking);
                throw;
            }
            return await MarkCancelledAsync(booking);
        }, call.Ct);

        _logger.LogInformation("Cancelled {Kind} booking {BookingId}", kind, bookingId);
        return dto;
    }

    /// <summary>True when the re-read positively shows the booking is gone (a failed re-read is not "gone").</summary>
    private async Task<bool> WasFoundGoneAsync(StudioCall call, StudioBooking booking)
    {
        try { return !await StillBookedAsync(call, call.Ct, booking, strict: true); }
        catch (Exception) { return false; }
    }

    private async Task<bool> StillBookedAsync(StudioCall call, CancellationToken ct, StudioBooking booking, bool strict)
    {
        try
        {
            var day = DateOnly.FromDateTime(booking.StartTime.DateTime);
            if (booking.Kind == "class")
            {
                var r = await _g.Staff(call, (token, c) => _g.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
                {
                    SiteId = _g.SiteId,
                    Authorization = token,
                    RequestClientId = booking.MindbodyClientId,
                    RequestStartDate = DayStart(day),
                    RequestEndDate = DayStart(day.AddDays(1)),
                    RequestLimit = 200
                }, cancellationToken: c));
                return r.Visits?.Any(v => v.Id == booking.BookingId && v.LateCancelled != true) ?? false;
            }
            else
            {
                var r = await _g.Staff(call, (token, c) => _g.Client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
                {
                    SiteId = _g.SiteId,
                    Authorization = token,
                    RequestClientId = booking.MindbodyClientId,
                    RequestStartDate = DayStart(day),
                    RequestEndDate = DayStart(day.AddDays(1)),
                    RequestLimit = 200
                }, cancellationToken: c));
                return r.Appointments?.Any(a => a.Id == booking.BookingId && !IsCancelled(a.Status)) ?? false;
            }
        }
        catch (Exception) when (!strict)
        {
            return true; // could not tell: assume still booked (outcome unknown)
        }
    }

    private async Task<CancelDto> MarkCancelledAsync(StudioBooking booking)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var row = await db.StudioBookings.FindAsync(booking.Kind, booking.BookingId);
        if (row != null && !row.Cancelled)
        {
            row.Cancelled = true;
            await db.SaveChangesAsync();
        }
        // the shopper may book this class / time again: free its booking claim
        if (!string.IsNullOrEmpty(booking.ClaimKey))
            await _claims.ReleaseAsync(booking.ClaimKey);
        return new CancelDto(booking.BookingId, "cancelled");
    }

    // ───────────────────────── 5. Trainers ─────────────────────────

    public async Task<IReadOnlyList<TrainerDto>> ListTrainersAsync(CancellationToken requestAborted)
    {
        using var call = new StudioCall(requestAborted);
        var all = new List<TrainerDto>();
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var offsetNow = offset;
            var r = await _g.Staff(call, (token, ct) => _g.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _g.SiteId,
                Authorization = token, // without the staff token Mindbody withholds the contact details
                RequestLimit = PageSize,
                RequestOffset = offsetNow
            }, cancellationToken: ct));
            var items = r.StaffMembers ?? [];
            all.AddRange(items.Select(s => new TrainerDto(s.Id, s.FirstName, s.LastName, s.Name, s.DisplayName, s.Email,
                s.MobilePhone, s.HomePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio,
                s.ImageUrl, s.Active, s.AppointmentInstructor, s.ClassTeacher)));
            offset += Math.Max(r.PaginationResponse?.PageSize ?? items.Count, 0);
            if (items.Count == 0 || offset >= (r.PaginationResponse?.TotalResults ?? 0)) return all;
        }
        throw new StudioException(502, "The studio returned too many staff members.");
    }

    // ───────────────────────── Studio client ─────────────────────────

    private static readonly string[] RequiredByTheStudio =
        ["AddressLine1", "City", "State", "PostalCode", "BirthDate", "MobilePhone", "ReferredBy"];

    private async Task<string> EnsureClientAsync(StudioCall call, string userName, StudioClientDetails d, StudioClient? local)
    {
        if (local != null) return local.MindbodyClientId;

        // ----- validate everything a new client needs before anything is written -----
        var missing = new List<string>();
        if (d.HomeLocationId is null or <= 0) missing.Add("homeLocationId");
        if (string.IsNullOrWhiteSpace(d.Address)) missing.Add("address");
        if (string.IsNullOrWhiteSpace(d.City)) missing.Add("city");
        if (string.IsNullOrWhiteSpace(d.State)) missing.Add("state");
        if (string.IsNullOrWhiteSpace(d.PostalCode)) missing.Add("postalCode");
        if (string.IsNullOrWhiteSpace(d.BirthDate)) missing.Add("birthDate");
        if (string.IsNullOrWhiteSpace(d.MobilePhone)) missing.Add("mobilePhone");
        if (string.IsNullOrWhiteSpace(d.ReferredBy)) missing.Add("referredBy");
        if (missing.Count > 0)
            throw new StudioException(422, "A first booking needs the new-client details: missing " + string.Join(", ", missing) + ".");

        if (!TryParseDate(d.BirthDate!, out var birth) || birth > DateOnly.FromDateTime(DateTime.UtcNow))
            throw new StudioException(422, "'birthDate' must be a past date (yyyy-MM-dd).");

        var required = await _g.Staff(call, (token, ct) => _g.Client.ClientApi.GetRequiredClientFields(
            new GetRequiredClientFieldsRequest { SiteId = _g.SiteId, Authorization = token }, cancellationToken: ct));
        var unsupported = (required.RequiredClientFields ?? []).Except(RequiredByTheStudio, StringComparer.OrdinalIgnoreCase).ToList();
        if (unsupported.Count > 0)
            throw new StudioException(422, "The studio also requires: " + string.Join(", ", unsupported) + ".");

        var referral = await _g.Staff(call, (token, ct) => _g.Client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = _g.SiteId, Authorization = token }, cancellationToken: ct));
        var referredBy = referral.ReferralTypes?.FirstOrDefault(t => string.Equals(t, d.ReferredBy!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (referredBy == null)
            throw new StudioException(422, "'referredBy' must be one of: " + string.Join(", ", referral.ReferralTypes ?? []) + ".");

        var locations = await LoadLocationsAsync(call);
        if (!locations.Any(l => l.Id == d.HomeLocationId))
            throw new StudioException(422, "'homeLocationId' is not a studio location.");

        var (first, last) = Names(userName, d);
        var newId = NewId(userName);
        var email = userName.Contains('@') ? userName : null;

        var created = await _claims.RunAsync("client:" + userName.ToLowerInvariant(), async recovered =>
        {
            var id = await FindClientIdAsync(call, call.Ct, newId, email);
            if (id != null) return new ClientIdDto(id);

            try
            {
                var r = await _g.Staff(call, (token, ct) => _g.Client.ClientApi.AddClient(new AddClientOperationRequest
                {
                    SiteId = _g.SiteId,
                    Authorization = token,
                    Body = new AddClientRequest
                    {
                        FirstName = first,
                        LastName = last,
                        Email = email,
                        NewId = newId,
                        AddressLine1 = d.Address!.Trim(),
                        City = d.City!.Trim(),
                        State = d.State!.Trim(),
                        PostalCode = d.PostalCode!.Trim(),
                        BirthDate = new DateTimeOffset(birth.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                        MobilePhone = d.MobilePhone!.Trim(),
                        ReferredBy = referredBy,
                        HomeLocation = new Location { Id = d.HomeLocationId },
                        SendAccountEmails = false,
                        SendScheduleEmails = false
                    }
                }, StudioGateway.NoRetry, ct), write: true);
                var created = r.Client?.Id;
                if (string.IsNullOrEmpty(created))
                    throw new StudioException(502, "The studio did not confirm the new client.");
                return new ClientIdDto(created);
            }
            catch (StudioUnknownOutcomeException)
            {
                using var window = call.NewReconcileWindow();
                var found = await TryFindClientIdAsync(call, window.Token, newId);
                if (found != null) return new ClientIdDto(found);
                throw;
            }
            catch (StudioException ex) when (ex.StatusCode is >= 400 and < 500)
            {
                // the studio may already hold this client (earlier attempt, another instance): adopt it
                var found = await TryFindClientIdAsync(call, call.Ct, newId);
                if (found != null) return new ClientIdDto(found);
                throw;
            }
        }, call.Ct);

        await SaveLocalClientAsync(userName, created.ClientId);
        return created.ClientId;
    }

    private async Task<string?> FindClientIdAsync(StudioCall call, CancellationToken ct, string newId, string? email)
    {
        var byId = await TryFindClientIdAsync(call, ct, newId);
        if (byId != null) return byId;
        return email == null ? null : await FindClientByEmailAsync(call, email);
    }

    private async Task<string?> TryFindClientIdAsync(StudioCall call, CancellationToken ct, string clientId)
    {
        try
        {
            var r = await _g.Staff(call, (token, c) => _g.Client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = _g.SiteId,
                Authorization = token,
                RequestClientIDs = new[] { clientId },
                RequestLimit = 5
            }, cancellationToken: c));
            return r.Clients?.FirstOrDefault(c => string.Equals(c.Id, clientId, StringComparison.OrdinalIgnoreCase))?.Id;
        }
        catch (StudioException ex) when (ex.StatusCode is 400 or 404)
        {
            return null; // the studio says there is no such client
        }
    }

    private async Task<string?> FindClientByEmailAsync(StudioCall call, string email)
    {
        if (!email.Contains('@')) return null;
        var r = await _g.Staff(call, (token, ct) => _g.Client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = _g.SiteId,
            Authorization = token,
            RequestSearchText = email,
            RequestLimit = 20
        }, cancellationToken: ct));
        var hits = (r.Clients ?? []).Where(c => string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase)).ToList();
        return hits.Count == 1 ? hits[0].Id : null;
    }

    /// <summary>A deterministic reference: the same user always gets the same one.</summary>
    public static string NewId(string userName)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(userName.Trim().ToLowerInvariant()));
        return "es" + Convert.ToHexString(hash)[..12].ToLowerInvariant();
    }

    private static (string First, string Last) Names(string userName, StudioClientDetails d)
    {
        var local = userName.Split('@')[0];
        var first = string.IsNullOrWhiteSpace(d.FirstName) ? (local.Length > 0 ? local : "Shopper") : d.FirstName.Trim();
        var last = string.IsNullOrWhiteSpace(d.LastName) ? "Shopper" : d.LastName.Trim();
        return (first, last);
    }

    // ───────────────────────── Local store ─────────────────────────

    private async Task<StudioClient?> FindLocalClientAsync(string userName)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == userName.ToLower());
    }

    private async Task SaveLocalClientAsync(string userName, string clientId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var key = userName.ToLowerInvariant();
        if (await db.StudioClients.FindAsync(key) != null) return;
        try
        {
            db.StudioClients.Add(new StudioClient { UserName = key, MindbodyClientId = clientId });
            await db.SaveChangesAsync();
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or ArgumentException)
        {
            // another request recorded the same client first
        }
    }

    private async Task<StudioBooking?> FindBookingAsync(string kind, long bookingId)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        return await db.StudioBookings.AsNoTracking().FirstOrDefaultAsync(b => b.Kind == kind && b.BookingId == bookingId);
    }

    // ───────────────────────── Helpers ─────────────────────────

    private static string AppointmentClaimKey(string userName, int typeId, int locationId, DateTimeOffset start) =>
        $"appt:{userName.ToLowerInvariant()}:{typeId}:{locationId}:{start.UtcTicks}";

    private static string ClassClaimKey(string userName, int classId) => $"class:{userName.ToLowerInvariant()}:{classId}";

    /// <summary>
    /// A date as the UTC instant whose calendar date is that day: the SDK writes DateTimeOffsets as UTC, and the
    /// studio compares the date digits.
    /// </summary>
    private static DateTimeOffset DayStart(DateOnly d) => new(d.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    public static bool TryParseDate(string s, out DateOnly date)
    {
        s = s.Trim();
        if (DateOnly.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out date)) return true;
        if (DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var dto))
        {
            date = DateOnly.FromDateTime(dto.DateTime); // the calendar date as written
            return true;
        }
        date = default;
        return false;
    }
}
