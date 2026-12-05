using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;
using AppointmentReqs = MindbodyPublicApi.Requests.AppointmentApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Read-side features: classes, session times, trainers, and the lookups the write side validates against.</summary>
public sealed class StudioCatalogService
{
    public const int PageSize = 100;
    public const int MaxPages = 200;
    public const int MaxClassRangeDays = 90;
    public const int MaxSlotRangeDays = 366;
    private const int ClassChunkDays = 14;

    private readonly MindbodyGateway _gw;
    private readonly SiteClock _clock;
    private readonly ILogger<StudioCatalogService> _logger;

    public StudioCatalogService(MindbodyGateway gw, SiteClock clock, ILogger<StudioCatalogService> logger)
    {
        _gw = gw;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>Walks every page of a read; the flag says the guard stopped it before the end.</summary>
    public static async Task<(List<T> Items, bool Truncated, int? Total)> PageAsync<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, PaginationResponse? Page)>> fetch, CancellationToken ct)
    {
        var all = new List<T>();
        var offset = 0;
        int? total = null;
        for (var page = 0; page < MaxPages; page++)
        {
            ct.ThrowIfCancellationRequested();
            var (items, p) = await fetch(offset, PageSize);
            var count = items?.Count ?? 0;
            if (items is not null) all.AddRange(items);
            total = p?.TotalResults ?? total;
            if (count == 0) return (all, false, total);
            offset += p?.PageSize is > 0 ? p.PageSize.Value : count;
            if (total is not null && offset >= total) return (all, false, total);
            if (total is null && count < PageSize) return (all, false, total);
        }
        return (all, true, total);
    }

    // ---- classes ------------------------------------------------------------------------------------------------

    public async Task<StudioClassListDto> ListClassesAsync(DateOnly? from, DateOnly? to, string? mindbodyClientId, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var today = await _clock.TodayAsync(ct);
        var start = from ?? today;
        var end = to ?? (from is null ? today.AddDays(7) : start.AddDays(7));
        if (end < start) throw StudioException.BadRequest("'from' must not be after 'to'.");
        if (end.DayNumber - start.DayNumber > MaxClassRangeDays)
            throw StudioException.BadRequest($"The range may cover at most {MaxClassRangeDays} days.");

        var now = await _clock.NowLocalAsync(ct);
        var byId = new Dictionary<int, Class>();
        var truncated = false;
        for (var chunkStart = start; chunkStart <= end; chunkStart = chunkStart.AddDays(ClassChunkDays))
        {
            var chunkEnd = chunkStart.AddDays(ClassChunkDays - 1) < end ? chunkStart.AddDays(ClassChunkDays - 1) : end;
            var (items, trunc, _) = await FetchClassesAsync(chunkStart, chunkEnd, null, null, true, zone, ct);
            truncated |= trunc;
            foreach (var c in items.Where(c => c.Id is not null)) byId[c.Id!.Value] = c;
        }

        var list = byId.Values
            .Where(c => c.StartDateTime is not null && c.EndDateTime is not null)
            .Where(c => IsAttendable(c, now))
            .Where(c => { var d = DateOnly.FromDateTime(SiteClock.Wall(c.StartDateTime!.Value)); return d >= start && d <= end; })
            .OrderBy(c => c.StartDateTime!.Value.DateTime).ThenBy(c => c.Id)
            .Select(c => ToDto(c, zone))
            .ToList();
        return new StudioClassListDto(start.ToString("yyyy-MM-dd"), end.ToString("yyyy-MM-dd"), list, truncated);
    }

    /// <summary>
    /// A class a shopper can attend: scheduled and shown to clients, not cancelled, bookable, and not over.
    /// </summary>
    public static bool IsAttendable(Class c, DateTime nowLocal)
        => c.IsCanceled != true && c.Active != false && c.IsAvailable != false
           && c.EndDateTime is not null && SiteClock.Wall(c.EndDateTime.Value) > nowLocal;

    private static StudioClassDto ToDto(Class c, TimeZoneInfo zone) => new(
        c.Id!.Value, c.ClassDescription?.Name,
        SiteClock.Iso(SiteClock.Wall(c.StartDateTime!.Value), zone), SiteClock.Iso(SiteClock.Wall(c.EndDateTime!.Value), zone),
        c.Location?.Id, c.Location?.Name, c.Staff?.DisplayName ?? c.Staff?.Name, c.MaxCapacity, c.TotalBooked);

    private async Task<(List<Class> Items, bool Truncated, int? Total)> FetchClassesAsync(
        DateOnly start, DateOnly end, IReadOnlyList<int>? classIds, string? clientId, bool shopperView, TimeZoneInfo zone, CancellationToken ct)
    {
        var s = SiteClock.ForMindbody(start.ToDateTime(TimeOnly.MinValue), zone);
        var e = SiteClock.ForMindbody(end.ToDateTime(new TimeOnly(23, 59, 59)), zone);
        return await PageAsync<Class>(async (offset, limit) =>
        {
            var r = await _gw.CallAsync(token => _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestStartDateTime = s,
                RequestEndDateTime = e,
                RequestClassIds = classIds,
                RequestClientId = clientId,
                RequestHideCanceledClasses = shopperView ? true : null,
                RequestSchedulingWindow = shopperView ? true : null,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return ((IReadOnlyList<Class>?)r.Classes, r.PaginationResponse);
        }, ct);
    }

    /// <summary>
    /// Finds one class in the timetable (today through the next 90 days). A shopper only gets a class this
    /// application offers shoppers (the same filter as the class list); an administrator gets any class in
    /// the timetable that is not cancelled.
    /// </summary>
    public async Task<Class> FindClassAsync(int classId, bool shopperView, string? clientId, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var today = await _clock.TodayAsync(ct);
        var (items, truncated, _) = await FetchClassesAsync(today, today.AddDays(MaxClassRangeDays), new[] { classId }, null, shopperView, zone, ct);
        var c = items.FirstOrDefault(x => x.Id == classId);
        if (c is null)
            throw StudioException.NotFound(truncated ? "The class could not be confirmed in the timetable." : $"Class {classId} is not in the studio's timetable.");
        if (c.IsCanceled == true) throw StudioException.Conflict($"Class {classId} is cancelled.");
        var now = await _clock.NowLocalAsync(ct);
        if (shopperView && !IsAttendable(c, now))
            throw StudioException.NotFound($"Class {classId} is not open to shoppers.");
        if (!shopperView && (c.EndDateTime is null || SiteClock.Wall(c.EndDateTime.Value) <= now))
            throw StudioException.Conflict($"Class {classId} is already over.");
        if (c.StartDateTime is null || c.EndDateTime is null) throw new StudioException(502, "The studio returned a class without times.");
        return c;
    }

    // ---- session types, locations ---------------------------------------------------------------------------------

    public async Task<SessionType> FindSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var (items, truncated, _) = await PageAsync<SessionType>(async (offset, limit) =>
        {
            var r = await _gw.CallAsync(token => _gw.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = token, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return ((IReadOnlyList<SessionType>?)r.SessionTypes, r.PaginationResponse);
        }, ct);
        var st = items.FirstOrDefault(s => s.Id == sessionTypeId);
        if (st is null)
            throw StudioException.NotFound(truncated ? "The session type could not be confirmed." : $"Session type {sessionTypeId} is not one of the studio's session types.");
        return st;
    }

    public async Task<Location> FindLocationAsync(int locationId, CancellationToken ct)
    {
        var (items, truncated, _) = await PageAsync<Location>(async (offset, limit) =>
        {
            var r = await _gw.CallAsync(token => _gw.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = token, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return ((IReadOnlyList<Location>?)r.Locations, r.PaginationResponse);
        }, ct);
        var l = items.FirstOrDefault(x => x.Id == locationId);
        if (l is null)
            throw StudioException.NotFound(truncated ? "The location could not be confirmed." : $"Location {locationId} is not a studio location.");
        return l;
    }

    // ---- session times ------------------------------------------------------------------------------------------

    public async Task<StudioSlotListDto> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (to < from) throw StudioException.BadRequest("'from' must not be after 'to'.");
        if (to.DayNumber - from.DayNumber >= MaxSlotRangeDays)
            throw StudioException.BadRequest($"The range may cover at most {MaxSlotRangeDays} days.");
        var zone = await _clock.GetZoneAsync(ct);
        var st = await FindSessionTypeAsync(sessionTypeId, ct);
        var length = st.DefaultTimeLength;
        if (length is null or <= 0)
            throw StudioException.Conflict($"Session type {sessionTypeId} has no standard length, so its end times are unknown.");

        // Mindbody lists a session type's start times as a daily grid with no date input, so the grid is read
        // once and expanded over each day of the range.
        var response = await _gw.CallAsync(token => _gw.Client.AppointmentApi.GetActiveSessionTimes(
            new AppointmentReqs.GetActiveSessionTimesOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = token, RequestSessionTypeIds = new[] { sessionTypeId },
            }, cancellationToken: ct), ct);
        IReadOnlyList<string> strings = response.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                      ?? response.ActiveSessionTimes ?? Array.Empty<string>();
        var times = new List<TimeOnly>();
        foreach (var s in strings)
        {
            if (TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) times.Add(t);
            else if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) times.Add(TimeOnly.FromDateTime(dt));
            else throw new StudioException(502, "The studio returned a session time that could not be read.");
        }
        times = times.Distinct().OrderBy(t => t).ToList();

        var slots = new List<StudioSlotDto>();
        for (var day = from; day <= to; day = day.AddDays(1))
            foreach (var t in times)
            {
                var start = day.ToDateTime(t);
                if (zone.IsInvalidTime(start)) continue;   // does not exist on a daylight-saving gap
                var end = start.AddMinutes(length.Value);
                slots.Add(new StudioSlotDto(SiteClock.Iso(start, zone), SiteClock.Iso(end, zone)));
            }
        return new StudioSlotListDto(sessionTypeId, from.ToString("yyyy-MM-dd"), to.ToString("yyyy-MM-dd"), slots, false);
    }

    // ---- trainers -----------------------------------------------------------------------------------------------

    public async Task<StudioTrainerListDto> ListTrainersAsync(CancellationToken ct)
    {
        var (items, truncated, total) = await PageAsync<Staff>(async (offset, limit) =>
        {
            var r = await _gw.CallAsync(token => _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _gw.SiteId, Authorization = token, RequestIncludeInactive = true, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return ((IReadOnlyList<Staff>?)r.StaffMembers, r.PaginationResponse);
        }, ct);
        var trainers = items
            .Where(s => s.Id is not null && (s.ClassTeacher == true || s.AppointmentInstructor == true))
            .OrderBy(s => s.Id)
            .Select(s => new StudioTrainerDto(s.Id!.Value, s.DisplayName ?? s.Name ?? $"{s.FirstName} {s.LastName}".Trim(), s.FirstName, s.LastName,
                s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country,
                s.Active, s.ClassTeacher, s.AppointmentInstructor))
            .ToList();
        return new StudioTrainerListDto(trainers, total, truncated);
    }
}
