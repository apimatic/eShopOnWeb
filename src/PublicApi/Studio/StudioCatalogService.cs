using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Reads of the studio's timetable, session times and staff.</summary>
public class StudioCatalogService
{
    private const int MaxPages = 200;
    private readonly MindbodyGateway _gw;
    private readonly SiteClock _clock;

    public StudioCatalogService(MindbodyGateway gateway, SiteClock clock)
    {
        _gw = gateway;
        _clock = clock;
    }

    // ---------------------------------------------------------------- classes

    /// <summary>The classes a shopper can attend between two dates (default: today and the next 7 days).</summary>
    public async Task<IReadOnlyList<StudioClassDto>> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var now = await _clock.NowAsync(ct);
        var start = from ?? DateOnly.FromDateTime(now);
        var end = to ?? start.AddDays(7);
        if (end < start)
            throw StudioException.BadRequest("invalid_range", "'to' must not be before 'from'.");

        var classes = await ReadClassesAsync(start, end, hideCanceled: true, schedulingWindow: true, classIds: null, ct);
        return classes
            .Where(c => IsAttendable(c, now))
            .Select(c => ToDto(c, zone))
            .Where(d => d is not null)
            .Select(d => d!)
            .OrderBy(d => d.StartTime.DateTime).ThenBy(d => d.Id)
            .ToList();
    }

    /// <summary>The classes shoppers can attend: not cancelled, shown to clients, with room, not over.</summary>
    public static bool IsAttendable(Class c, DateTime siteNow)
        => c.Id is not null
           && c.IsCanceled != true
           && c.Active == true
           && c.IsAvailable == true
           && c.StartDateTime is not null && c.EndDateTime is not null
           && WallOf(c.EndDateTime) > siteNow;

    public static DateTime WallOf(DateTimeOffset? wire)
        => DateTime.SpecifyKind(wire!.Value.UtcDateTime, DateTimeKind.Unspecified);

    public Task<List<Class>> ReadClassesAsync(DateOnly start, DateOnly end, bool hideCanceled, bool schedulingWindow,
        IReadOnlyList<int>? classIds, CancellationToken ct)
        => _gw.ReadAllAsync<Class>("GetClasses", true, MaxPages, async (token, limit, offset, c) =>
        {
            var r = await _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestStartDateTime = await _clock.DateParamAsync(start.ToDateTime(TimeOnly.MinValue), c),
                RequestEndDateTime = await _clock.DateParamAsync(end.ToDateTime(TimeOnly.MinValue), c),
                RequestHideCanceledClasses = hideCanceled,
                RequestSchedulingWindow = schedulingWindow ? true : null,
                RequestClassIds = classIds,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        }, ct);

    public static StudioClassDto? ToDto(Class c, TimeZoneInfo zone)
    {
        var start = SiteClock.FromWire(c.StartDateTime, zone);
        var end = SiteClock.FromWire(c.EndDateTime, zone);
        if (c.Id is null || start is null || end is null) return null;
        var spots = c.MaxCapacity is int max && c.TotalBooked is int booked ? Math.Max(0, max - booked) : (int?)null;
        // only whitelisted fields: a class also carries the clients booked into it, which never leave this app
        return new StudioClassDto(c.Id.Value, c.ClassDescription?.Name, c.Location?.Id, c.Location?.Name,
            c.Staff?.DisplayName ?? c.Staff?.Name, start.Value, end.Value, spots);
    }

    // --------------------------------------------------------------- sessions

    /// <summary>The appointment session types this studio offers online.</summary>
    public async Task<List<SessionType>> ReadAppointmentTypesAsync(CancellationToken ct)
    {
        var all = await _gw.ReadAllAsync<SessionType>("GetSessionTypes", true, 20, async (token, limit, offset, c) =>
        {
            var r = await _gw.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestOnlineOnly = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, ct);
        return all.Where(s => s.Type == Type1.Appointment).ToList();
    }

    public async Task<SessionType> RequireSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var type = (await ReadAppointmentTypesAsync(ct)).FirstOrDefault(s => s.Id == sessionTypeId);
        if (type is null)
            throw StudioException.NotFound("session_type_not_found", "That is not a session type the studio offers online.");
        return type;
    }

    /// <summary>The times of day a session of this type can start (the studio's start grid).</summary>
    public async Task<List<TimeSpan>> ReadStartGridAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await _gw.ReadAsync("GetActiveSessionTimes", true, (token, c) => _gw.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestSessionTypeIds = new[] { sessionTypeId },
            }, cancellationToken: c), ct);
        var raw = r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes;
        var grid = new List<TimeSpan>();
        foreach (var text in raw ?? Array.Empty<string>())
        {
            if (!TimeSpan.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var t) || t < TimeSpan.Zero || t >= TimeSpan.FromDays(1))
                throw StudioException.Dependency("studio_unreadable", "The studio's session times could not be read.");
            grid.Add(t);
        }
        grid.Sort();
        return grid.Distinct().ToList();
    }

    public static int LengthMinutes(SessionType type) => type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : 60;

    /// <summary>
    /// Every time a session of this type can start on each day between the two dates, trainer free or not.
    /// The grid is read once and expanded locally, so any range works.
    /// </summary>
    public async Task<IReadOnlyList<StudioSlotDto>> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (to < from)
            throw StudioException.BadRequest("invalid_range", "'to' must not be before 'from'.");
        var type = await RequireSessionTypeAsync(sessionTypeId, ct);
        var grid = await ReadStartGridAsync(sessionTypeId, ct);
        var zone = await _clock.GetZoneAsync(ct);
        var length = TimeSpan.FromMinutes(LengthMinutes(type));

        var slots = new List<StudioSlotDto>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var t in grid)
            {
                var wall = day.ToDateTime(TimeOnly.MinValue) + t;
                if (zone.IsInvalidTime(wall)) continue; // does not exist on a spring-forward day
                var startAt = SiteClock.WallToOffset(wall, zone);
                // the end is a real elapsed length later (an hour is an hour across a clock change)
                var endAt = TimeZoneInfo.ConvertTime(startAt.Add(length), zone);
                slots.Add(new StudioSlotDto(sessionTypeId, startAt, endAt));
            }
            if (day == DateOnly.MaxValue) break;
        }
        return slots;
    }

    // ------------------------------------------------------------------ staff

    /// <summary>Every trainer with all their contact details (front desk only).</summary>
    public async Task<IReadOnlyList<StudioTrainerDto>> ListTrainersAsync(CancellationToken ct)
    {
        var staff = await _gw.ReadAllAsync<Staff>("GetStaff", true, 50, async (token, limit, offset, c) =>
        {
            var r = await _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        }, ct);

        // without the permission to view staff the studio silently answers with the public fields only
        if (staff.Count > 0 && staff.All(s => s.Active is null))
            throw StudioException.Dependency("staff_view_permission_missing",
                "The studio login used by this application may not view staff contact details.");

        return staff
            .OrderBy(s => s.LastName).ThenBy(s => s.FirstName).ThenBy(s => s.Id)
            .Select(s => new StudioTrainerDto(s.Id, s.Name, s.FirstName, s.LastName, s.DisplayName, s.Email, s.MobilePhone,
                s.HomePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Active, s.ClassTeacher,
                s.AppointmentInstructor, s.Bio, s.ImageUrl))
            .ToList();
    }
}
