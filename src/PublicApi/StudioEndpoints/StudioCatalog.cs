using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Read-side studio features: classes, session times, trainers and the lookups that bookings validate against.</summary>
public class StudioCatalog
{
    public const int PageSize = 100;
    public const int MaxPages = 50;
    public const int ChunkDays = 31;
    public const int MaxSlots = 100_000;

    private readonly StudioGateway _gateway;
    private readonly SiteClock _clock;
    private readonly string _siteId;

    public StudioCatalog(StudioGateway gateway, SiteClock clock, IOptions<MindbodySettings> settings)
    {
        _gateway = gateway;
        _clock = clock;
        _siteId = settings.Value.SiteId!;
    }

    public SiteClock Clock => _clock;
    public string SiteId => _siteId;

    // ---- paging ----------------------------------------------------------------------------------------

    /// <summary>Walks limit/offset pages, bounded by <see cref="MaxPages"/>; reports whether it stopped short.</summary>
    public static async Task<(List<T> Items, bool Truncated, int? Total)> ReadAllAsync<T>(
        Func<int, Task<(IReadOnlyList<T>? Items, int? Total)>> fetch, CancellationToken ct)
    {
        var all = new List<T>();
        int? total = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var (items, t) = await fetch(page * PageSize);
            total = t ?? total;
            var count = items?.Count ?? 0;
            if (items is not null) all.AddRange(items);
            if (count < PageSize || (total.HasValue && all.Count >= total.Value))
                return (all, false, total);
            ct.ThrowIfCancellationRequested();
        }
        return (all, true, total);
    }

    // ---- classes ---------------------------------------------------------------------------------------

    public async Task<ListStudioClassesResponse> ListClassesAsync(DateOnly? from, DateOnly? to, Guid correlationId, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var start = from ?? _clock.Today(zone);
        var end = to ?? start.AddDays(7);
        if (end < start)
            throw new StudioException(400, "'to' must not be before 'from'.");

        var response = new ListStudioClassesResponse(correlationId);
        var now = _clock.UtcNow;
        var seen = new HashSet<int>();
        for (var chunkStart = start; chunkStart <= end; chunkStart = chunkStart.AddDays(ChunkDays))
        {
            var chunkEnd = chunkStart.AddDays(ChunkDays - 1) < end ? chunkStart.AddDays(ChunkDays - 1) : end;
            var cs = chunkStart;
            var (items, truncated, total) = await ReadAllAsync<Class>(async offset =>
            {
                var r = await _gateway.CallAsync("GetClasses", token => _gateway.Client.ClassApi.GetClasses(new GetClassesOperationRequest
                {
                    SiteId = _siteId,
                    Authorization = token,
                    RequestStartDateTime = Midnight(cs),
                    RequestEndDateTime = Midnight(chunkEnd.AddDays(1)), // the studio treats the end as an exclusive instant; the day filter below trims the extra midnight
                    RequestHideCanceledClasses = true,
                    RequestSchedulingWindow = true,
                    RequestLimit = PageSize,
                    RequestOffset = offset,
                }, cancellationToken: ct), ct);
                return (r.Classes, r.PaginationResponse?.TotalResults);
            }, ct);
            response.IsTruncated |= truncated;
            response.TotalResults = (response.TotalResults ?? 0) + total;

            foreach (var c in items)
            {
                if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) continue;
                if (!Attendable(c)) continue;
                var s = SiteClock.FromWall(zone, SiteClock.Wall(c.StartDateTime.Value));
                var e = SiteClock.FromWall(zone, SiteClock.Wall(c.EndDateTime.Value));
                if (s is null || e is null || s.Value <= now) continue;
                var day = DateOnly.FromDateTime(s.Value.DateTime);
                if (day < start || day > end || !seen.Add(c.Id.Value)) continue;
                response.Classes.Add(ToDto(c, s.Value, e.Value));
            }
        }
        response.Classes = response.Classes
            .OrderBy(c => DateTimeOffset.Parse(c.StartTime, CultureInfo.InvariantCulture))
            .ToList();
        return response;
    }

    /// <summary>The classes shoppers can attend: not cancelled, active, bookable now, and not full.</summary>
    public static bool Attendable(Class c) =>
        c.IsCanceled != true && c.Active != false && c.IsAvailable == true
        && !(c.MaxCapacity.HasValue && c.TotalBooked.HasValue && c.TotalBooked >= c.MaxCapacity);

    public static StudioClassDto ToDto(Class c, DateTimeOffset start, DateTimeOffset end) => new()
    {
        Id = c.Id!.Value,
        Name = c.ClassDescription?.Name,
        StartTime = SiteClock.Iso(start),
        EndTime = SiteClock.Iso(end),
        LocationId = c.Location?.Id,
        LocationName = c.Location?.Name,
        Trainer = c.Staff?.DisplayName ?? c.Staff?.Name,
        SpotsLeft = c.MaxCapacity.HasValue && c.TotalBooked.HasValue ? Math.Max(0, c.MaxCapacity.Value - c.TotalBooked.Value) : null,
    };

    private static DateTimeOffset Midnight(DateOnly d) => new(d.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    /// <summary>Finds one class by id. Shopper mode applies the "shoppers can attend" window; admin mode searches the whole timetable.</summary>
    public async Task<Class?> FindClassAsync(int classId, bool shopper, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var today = _clock.Today(zone);
        var from = shopper ? today.AddDays(-1) : today.AddYears(-1);
        var to = today.AddYears(2);
        var r = await _gateway.CallAsync("GetClasses", token => _gateway.Client.ClassApi.GetClasses(new GetClassesOperationRequest
        {
            SiteId = _siteId,
            Authorization = token,
            RequestClassIds = [classId],
            RequestStartDateTime = Midnight(from),
            RequestEndDateTime = Midnight(to),
            RequestHideCanceledClasses = shopper ? true : null,
            RequestSchedulingWindow = shopper ? true : null,
        }, cancellationToken: ct), ct);
        return r.Classes?.FirstOrDefault(c => c.Id == classId);
    }

    // ---- session types / slots -------------------------------------------------------------------------

    public async Task<SessionType?> FindSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var (items, truncated, _) = await ReadAllAsync<SessionType>(async offset =>
        {
            var r = await _gateway.CallAsync("GetSessionTypes", token => _gateway.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _siteId, Authorization = token, RequestOnlineOnly = true, RequestLimit = PageSize, RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, ct);
        var found = items.FirstOrDefault(s => s.Id == sessionTypeId);
        if (found is null && truncated)
            throw new StudioException(503, "The studio's session types could not be fully read; try again.");
        return found;
    }

    public async Task<bool> LocationExistsAsync(int locationId, CancellationToken ct)
    {
        var (items, truncated, _) = await ReadAllAsync<Location>(async offset =>
        {
            var r = await _gateway.CallAsync("GetLocations", token => _gateway.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _siteId, Authorization = token, RequestLimit = PageSize, RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        }, ct);
        if (items.Any(l => l.Id == locationId)) return true;
        if (truncated) throw new StudioException(503, "The studio's locations could not be fully read; try again.");
        return false;
    }

    /// <summary>The session type's start-time grid (times of day), independent of trainer availability.</summary>
    public async Task<List<TimeOnly>> GetGridAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await _gateway.CallAsync("GetActiveSessionTimes", token => _gateway.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = _siteId, Authorization = token, RequestSessionTypeIds = [sessionTypeId],
            }, cancellationToken: ct), ct);

        // The per-type list is not paged; the merged top-level list is, so it is only a fallback.
        IReadOnlyList<string>? raw = r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes;
        if (raw is null)
        {
            var (items, truncated, _) = await ReadAllAsync<string>(async offset =>
            {
                var p = await _gateway.CallAsync("GetActiveSessionTimes", token => _gateway.Client.AppointmentApi.GetActiveSessionTimes(
                    new GetActiveSessionTimesOperationRequest
                    {
                        SiteId = _siteId, Authorization = token, RequestSessionTypeIds = [sessionTypeId], RequestLimit = PageSize, RequestOffset = offset,
                    }, cancellationToken: ct), ct);
                return (p.ActiveSessionTimes, p.PaginationResponse?.TotalResults);
            }, ct);
            if (truncated) throw new StudioException(503, "The session times could not be fully read; try again.");
            raw = items;
        }

        var grid = new List<TimeOnly>();
        foreach (var s in raw)
        {
            if (!TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
                throw new StudioException(503, "The studio returned a session time that could not be read.");
            grid.Add(t);
        }
        return grid.Distinct().OrderBy(t => t).ToList();
    }

    public static int LengthMinutes(SessionType type)
    {
        if (type.DefaultTimeLength is not > 0)
            throw new StudioException(422, $"Session type '{type.Name}' has no set length, so its end times cannot be given.");
        return type.DefaultTimeLength.Value;
    }

    public async Task<ListStudioSlotsResponse> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, Guid correlationId, CancellationToken ct)
    {
        if (to < from) throw new StudioException(400, "'to' must not be before 'from'.");
        var type = await FindSessionTypeAsync(sessionTypeId, ct)
            ?? throw new StudioException(404, "Unknown session type.");
        if (type.Type?.Value != "Appointment")
            throw new StudioException(422, "That session type is not a one-to-one session.");
        var length = LengthMinutes(type);
        var zone = await _clock.GetZoneAsync(ct);
        var grid = await GetGridAsync(sessionTypeId, ct);

        var response = new ListStudioSlotsResponse(correlationId) { SessionTypeId = sessionTypeId };
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var time in grid)
            {
                var start = SiteClock.FromWall(zone, day.ToDateTime(time));
                if (start is null) continue; // the local time does not exist that day (clock change)
                if (response.Slots.Count >= MaxSlots) { response.IsTruncated = true; return response; }
                var end = TimeZoneInfo.ConvertTime(start.Value.AddMinutes(length), zone);
                response.Slots.Add(new StudioSlotDto { StartTime = SiteClock.Iso(start.Value), EndTime = SiteClock.Iso(end) });
            }
        }
        return response;
    }

    // ---- trainers --------------------------------------------------------------------------------------

    public async Task<ListStudioTrainersResponse> ListTrainersAsync(Guid correlationId, CancellationToken ct)
    {
        var (items, truncated, total) = await ReadAllAsync<Staff>(async offset =>
        {
            var r = await _gateway.CallAsync("GetStaff", token => _gateway.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _siteId, Authorization = token, RequestIncludeInactive = true, RequestLimit = PageSize, RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        }, ct);

        var response = new ListStudioTrainersResponse(correlationId) { IsTruncated = truncated, TotalResults = total };
        foreach (var s in items)
        {
            response.Trainers.Add(new StudioTrainerDto
            {
                Id = s.Id, FirstName = s.FirstName, LastName = s.LastName, DisplayName = s.DisplayName, Active = s.Active,
                Email = s.Email, MobilePhone = s.MobilePhone, HomePhone = s.HomePhone, WorkPhone = s.WorkPhone,
                Address = s.Address, City = s.City, State = s.State, PostalCode = s.PostalCode, Country = s.Country,
                Bio = s.Bio, ImageUrl = s.ImageUrl, AppointmentInstructor = s.AppointmentInstructor, ClassTeacher = s.ClassTeacher,
            });
        }
        response.ContactDetailsMasked = items.Count > 0 && items.All(s =>
            s.Email is null && s.MobilePhone is null && s.HomePhone is null && s.WorkPhone is null && s.Address is null);
        return response;
    }

    // ---- bookable trainers -----------------------------------------------------------------------------

    /// <summary>The trainer who can take an appointment at that wall-clock start (the given one, or the lowest-id one free).</summary>
    public async Task<long?> PickTrainerAsync(int sessionTypeId, int locationId, long? staffId, DateTime wallStart, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(wallStart);
        var (items, truncated, _) = await ReadAllAsync<Availability>(async offset =>
        {
            var r = await _gateway.CallAsync("GetBookableItems", token => _gateway.Client.AppointmentApi.GetBookableItems(
                new GetBookableItemsOperationRequest
                {
                    SiteId = _siteId, Authorization = token, RequestSessionTypeIds = [sessionTypeId], RequestLocationIds = [locationId],
                    RequestStaffIds = staffId is null ? null : [staffId.Value],
                    RequestStartDate = Midnight(day), RequestEndDate = Midnight(day.AddDays(1)), RequestLimit = PageSize, RequestOffset = offset,
                }, cancellationToken: ct), ct);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        }, ct);

        var free = items
            .Where(a => a.Staff?.Id is not null && a.StartDateTime is not null)
            .Where(a => SiteClock.Wall(a.StartDateTime!.Value) <= wallStart
                        && wallStart <= SiteClock.Wall(a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime!.Value))
            .Select(a => a.Staff!.Id!.Value)
            .OrderBy(id => id)
            .ToList();
        if (free.Count == 0 && truncated)
            throw new StudioException(503, "Trainer availability could not be fully read; try again.");
        return free.Count == 0 ? null : free[0];
    }
}
