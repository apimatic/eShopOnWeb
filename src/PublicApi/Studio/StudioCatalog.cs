using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Reads of the studio's timetable, session types, locations and trainers.</summary>
public class StudioCatalog
{
    public const int MaxClassSpanDays = 62;
    public const int MaxSlotSpanDays = 366;

    private readonly StudioGateway _gw;
    private readonly SiteClock _clock;

    public StudioCatalog(StudioGateway gateway, SiteClock clock)
    {
        _gw = gateway;
        _clock = clock;
    }

    // ---------------------------------------------------------------- classes

    /// <summary>The one rule for "a class a shopper can attend"; used by the list and by booking.</summary>
    /// <summary>Class times are the site's wall clock (no offset on the wire; the SDK tags them as UTC), so read the clock reading.</summary>
    public static DateTimeOffset Start(Class c, TimeZoneInfo zone) => SiteClock.FromSiteWall(c.StartDateTime!.Value.DateTime, zone);

    public static DateTimeOffset End(Class c, TimeZoneInfo zone) => SiteClock.FromSiteWall(c.EndDateTime!.Value.DateTime, zone);

    public static bool IsAttendable(Class c, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) return false;
        if (c.Active == false || c.IsCanceled == true) return false;
        if (Start(c, zone) < now) return false;
        if (c.MaxCapacity is > 0 && (c.TotalBooked ?? 0) >= c.MaxCapacity) return false;
        return true;
    }

    private static DateTimeOffset UtcNoon(DateOnly d) => new(d.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);

    public async Task<(List<Class> Classes, bool Truncated, int Total)> FetchClassesAsync(
        DateOnly from, DateOnly to, IReadOnlyList<int>? ids, CancellationToken ct)
    {
        // Mindbody compares dates only: ask for a day either side and re-filter by the site's calendar day.
        var start = UtcNoon(from.AddDays(-1));
        var end = UtcNoon(to.AddDays(1));
        return await StudioGateway.PageAllAsync<Class>(async (offset, limit) =>
        {
            var r = await _gw.PublicAsync((o, c) => _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _gw.SiteId,
                RequestClassIds = ids,
                RequestStartDateTime = start,
                RequestEndDateTime = end,
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, o, c), ct);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        });
    }

    public async Task<StudioClassListResponse> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var zone = await _clock.ZoneAsync(ct);
        var today = DateOnly.FromDateTime(SiteClock.InSite(_clock.UtcNow, zone).DateTime);
        var f = from ?? today;
        var t = to ?? (from is null ? today.AddDays(7) : f.AddDays(7));
        if (t < f) throw new StudioException(HttpStatusCode.BadRequest, "'to' must not be before 'from'.");
        if (t.DayNumber - f.DayNumber > MaxClassSpanDays)
            throw new StudioException(HttpStatusCode.BadRequest, $"The range may span at most {MaxClassSpanDays} days.");

        var (classes, truncated, total) = await FetchClassesAsync(f, t, null, ct);
        var windowStart = SiteClock.FromSiteWall(f.ToDateTime(TimeOnly.MinValue), zone);
        var windowEnd = SiteClock.FromSiteWall(t.AddDays(1).ToDateTime(TimeOnly.MinValue), zone);
        var now = _clock.UtcNow;
        var list = classes
            .Where(c => IsAttendable(c, now, zone) && Start(c, zone) >= windowStart && Start(c, zone) < windowEnd)
            .OrderBy(c => Start(c, zone))
            .Select(c => ToDto(c, zone))
            .ToList();
        return new StudioClassListResponse(list, truncated, total);
    }

    public static StudioClassDto ToDto(Class c, TimeZoneInfo zone) => new(
        c.Id!.Value,
        c.ClassDescription?.Name ?? "Class",
        c.ClassDescription?.Description,
        c.Location?.Id,
        c.Location?.Name,
        c.Staff?.Id is long id ? (int)id : null,
        c.Staff?.DisplayName ?? c.Staff?.Name,
        c.MaxCapacity is > 0 ? Math.Max(0, c.MaxCapacity.Value - (c.TotalBooked ?? 0)) : null,
        SiteClock.Iso(Start(c, zone), zone),
        SiteClock.Iso(End(c, zone), zone));

    /// <summary>A class the shopper may attend, or a refusal with the reason.</summary>
    public async Task<Class> RequireAttendableClassAsync(int classId, bool forStaff, CancellationToken ct)
    {
        var zone = await _clock.ZoneAsync(ct);
        var (classes, _, _) = await FetchClassesAsync(DateOnly.FromDateTime(_clock.UtcNow.UtcDateTime), DateOnly.FromDateTime(_clock.UtcNow.UtcDateTime).AddDays(MaxSlotSpanDays), [classId], ct);
        var c = classes.FirstOrDefault(x => x.Id == classId)
            ?? throw new StudioException(HttpStatusCode.NotFound, "There is no such class in the timetable.");
        if (!IsAttendable(c, _clock.UtcNow, zone))
            throw new StudioException(HttpStatusCode.Conflict, "That class cannot be booked (it is full, cancelled or has started).");
        return c;
    }

    // ------------------------------------------------------- session types

    public async Task<SessionType> RequireSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var (types, truncated, _) = await StudioGateway.PageAllAsync<SessionType>(async (offset, limit) =>
        {
            var r = await _gw.PublicAsync((o, c) => _gw.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _gw.SiteId,
                RequestOnlineOnly = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, o, c), ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        });
        var t = types.FirstOrDefault(x => x.Id == sessionTypeId && x.Type == Type1.Appointment);
        if (t == null)
        {
            if (truncated) throw new StudioException(HttpStatusCode.ServiceUnavailable, "The studio's session catalogue is incomplete; try again later.");
            throw new StudioException(HttpStatusCode.NotFound, "There is no such bookable session type.");
        }
        if (t.DefaultTimeLength is null or <= 0)
            throw new StudioException(HttpStatusCode.UnprocessableEntity, "That session type has no length configured.");
        return t;
    }

    public async Task<Location> RequireLocationAsync(int locationId, CancellationToken ct)
    {
        var (locs, truncated, _) = await StudioGateway.PageAllAsync<Location>(async (offset, limit) =>
        {
            var r = await _gw.PublicAsync((o, c) => _gw.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _gw.SiteId,
                RequestLimit = limit,
                RequestOffset = offset,
            }, o, c), ct);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        });
        var l = locs.FirstOrDefault(x => x.Id == locationId);
        if (l == null)
        {
            if (truncated) throw new StudioException(HttpStatusCode.ServiceUnavailable, "The studio's location list is incomplete; try again later.");
            throw new StudioException(HttpStatusCode.UnprocessableEntity, "That is not one of the studio's locations.");
        }
        return l;
    }

    public async Task RequireReferralTypeAsync(string referredBy, CancellationToken ct)
    {
        var r = await _gw.StaffAsync((tok, o, c) => _gw.Client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = _gw.SiteId, Authorization = tok }, o, c), ct);
        if (r.ReferralTypes == null || !r.ReferralTypes.Contains(referredBy, StringComparer.Ordinal))
            throw new StudioException(HttpStatusCode.UnprocessableEntity,
                "'referredBy' must be one of: " + string.Join(", ", r.ReferralTypes ?? []));
    }

    // ----------------------------------------------------------- session times

    /// <summary>Times-of-day on the studio's start grid for a session type (the full, unpaginated set).</summary>
    public async Task<List<TimeSpan>> SessionGridAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await _gw.PublicAsync((o, c) => _gw.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = _gw.SiteId,
            RequestSessionTypeIds = [sessionTypeId],
        }, o, c), ct);
        var strings = r.SessionTypeActiveSessionTimes?.FirstOrDefault(x => x.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                      ?? [];
        var times = new List<TimeSpan>();
        foreach (var s in strings)
        {
            if (!TryTimeOfDay(s, out var tod))
                throw new StudioException(HttpStatusCode.BadGateway, "The studio returned a session time that could not be read.");
            times.Add(tod);
        }
        return times.Distinct().OrderBy(x => x).ToList();
    }

    private static bool TryTimeOfDay(string s, out TimeSpan tod)
    {
        if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) { tod = dt.TimeOfDay; return true; }
        if (TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out tod)) return true;
        tod = default;
        return false;
    }

    public async Task<StudioSlotListResponse> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (to < from) throw new StudioException(HttpStatusCode.BadRequest, "'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber > MaxSlotSpanDays)
            throw new StudioException(HttpStatusCode.BadRequest, $"The range may span at most {MaxSlotSpanDays} days.");
        var zone = await _clock.ZoneAsync(ct);
        var type = await RequireSessionTypeAsync(sessionTypeId, ct);
        var grid = await SessionGridAsync(sessionTypeId, ct);
        var now = _clock.UtcNow;
        var length = TimeSpan.FromMinutes(type.DefaultTimeLength!.Value);

        var slots = new List<StudioSlotDto>();
        for (var d = from; d <= to; d = d.AddDays(1))
        {
            foreach (var tod in grid)
            {
                var start = SiteClock.FromSiteWall(d.ToDateTime(TimeOnly.MinValue) + tod, zone);
                if (start < now) continue;
                slots.Add(new StudioSlotDto(SiteClock.Iso(start, zone), SiteClock.Iso(start + length, zone)));
            }
        }
        return new StudioSlotListResponse(sessionTypeId, type.Name ?? "", slots);
    }

    /// <summary>
    /// Confirms a requested appointment start is on the type's grid and inside real availability; returns the
    /// staff member and resources to book with.
    /// </summary>
    public async Task<(long StaffId, bool StaffRequested, IReadOnlyList<int>? ResourceIds, DateTimeOffset Start, DateTimeOffset End)>
        ValidateAppointmentAsync(SessionType type, int locationId, DateTimeOffset requested, long? staffId, CancellationToken ct)
    {
        var zone = await _clock.ZoneAsync(ct);
        var start = SiteClock.InSite(requested, zone);
        if (start < _clock.UtcNow)
            throw new StudioException(HttpStatusCode.Conflict, "That session time has already passed.");
        var wall = start.DateTime;
        var grid = await SessionGridAsync(type.Id!.Value, ct);
        if (!grid.Contains(wall.TimeOfDay))
            throw new StudioException(HttpStatusCode.UnprocessableEntity, "That is not a time a session can start.");

        var day = DateOnly.FromDateTime(wall);
        var (items, truncated, _) = await StudioGateway.PageAllAsync<Availability>(async (offset, limit) =>
        {
            var r = await _gw.StaffAsync((tok, o, c) => _gw.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = tok,
                RequestSessionTypeIds = [type.Id!.Value],
                RequestStartDate = UtcNoon(day),
                RequestEndDate = UtcNoon(day),
                RequestLocationIds = [locationId],
                RequestStaffIds = staffId is long s ? [s] : null,
                RequestIgnoreDefaultSessionLength = false,
                RequestIncludeResourceAvailability = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, o, c), ct);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        });
        if (truncated)
            throw new StudioException(HttpStatusCode.ServiceUnavailable, "The studio's availability is incomplete; try again later.");

        var length = TimeSpan.FromMinutes(type.DefaultTimeLength!.Value);
        // Availability times are the site's wall clock, tagged as UTC by the SDK parser: read the clock reading.
        var matches = items
            .Where(a => a.StartDateTime != null && a.BookableEndDateTime != null && a.Staff?.Id != null)
            .Where(a => a.StartDateTime!.Value.DateTime <= wall && wall <= a.BookableEndDateTime!.Value.DateTime)
            .OrderBy(a => a.Staff!.Id)
            .ToList();
        var pick = matches.FirstOrDefault()
            ?? throw new StudioException(HttpStatusCode.Conflict, "No trainer is free at that time.");
        if (type.ResourceRequired == true)
        {
            var res = pick.ResourceAvailabilities?.Where(r => r.ResourceId != null).Select(r => r.ResourceId!.Value).Take(1).ToList();
            if (res == null || res.Count == 0)
                throw new StudioException(HttpStatusCode.Conflict, "No resource is free at that time.");
            return (pick.Staff!.Id!.Value, staffId != null, res, start, start + length);
        }
        return (pick.Staff!.Id!.Value, staffId != null, null, start, start + length);
    }

    // ----------------------------------------------------------------- trainers

    public async Task<StudioTrainerListResponse> ListTrainersAsync(CancellationToken ct)
    {
        var (staff, truncated, total) = await StudioGateway.PageAllAsync<Staff>(async (offset, limit) =>
        {
            var r = await _gw.StaffAsync((tok, o, c) => _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = tok,
                RequestLimit = limit,
                RequestOffset = offset,
            }, o, c), ct);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        });
        var list = staff
            .Where(s => s.Active != false && (s.ClassTeacher == true || s.AppointmentInstructor == true))
            .Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName,
                s.DisplayName ?? $"{s.FirstName} {s.LastName}".Trim(), s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone,
                s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio, s.ImageUrl, s.ClassTeacher, s.AppointmentInstructor))
            .ToList();
        return new StudioTrainerListResponse(list, truncated, total);
    }

    // -------------------------------------------------------------- schedule

    /// <summary>The client's own visits and appointments around a time, for ownership and reconciliation.</summary>
    public async Task<List<VisitWithWaitlistInfo>> ClientScheduleAsync(string clientId, DateTimeOffset around, CancellationToken ct)
    {
        var from = UtcNoon(DateOnly.FromDateTime(around.UtcDateTime).AddDays(-1));
        var to = UtcNoon(DateOnly.FromDateTime(around.UtcDateTime).AddDays(1));
        var (visits, truncated, _) = await StudioGateway.PageAllAsync<VisitWithWaitlistInfo>(async (offset, limit) =>
        {
            var r = await _gw.StaffAsync((tok, o, c) => _gw.Client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = tok,
                RequestClientId = clientId,
                RequestStartDate = from,
                RequestEndDate = to,
                RequestIncludeWaitlistEntries = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, o, c), ct);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        });
        if (truncated) throw new StudioException(HttpStatusCode.ServiceUnavailable, "The client's schedule is incomplete; try again later.");
        return visits;
    }
}
