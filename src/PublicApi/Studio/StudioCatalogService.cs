using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Read-only studio features: classes, session times, trainers.</summary>
public class StudioCatalogService
{
    public const int MaxClassDays = 62;
    public const int MaxSlotDays = 366;
    private const int MaxClassPages = 10;

    private readonly MindbodyGateway _mb;
    private readonly StudioLookups _lookups;
    private readonly StudioClientService _clients;
    private readonly TimeProvider _time;

    public StudioCatalogService(MindbodyGateway mb, StudioLookups lookups, StudioClientService clients, TimeProvider time)
    {
        _mb = mb;
        _lookups = lookups;
        _clients = clients;
        _time = time;
    }

    // ---- classes -------------------------------------------------------------------------

    public async Task<ClassListResponse> ListClassesAsync(string userName, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var zone = await _lookups.GetZoneAsync(ct);
        var today = StudioTime.Today(_time, zone);
        var start = from ?? today;
        var end = to ?? start.AddDays(7);
        if (end < start) throw StudioException.BadRequest("'from' must not be after 'to'.");
        if (end.DayNumber - start.DayNumber + 1 > MaxClassDays)
            throw StudioException.BadRequest($"The range may cover at most {MaxClassDays} days.");

        var viewer = await _clients.FindReadyAsync(userName, ct);
        var (classes, total, truncated) = await _mb.PagedAsync<Class>(async (tok, limit, offset, c) =>
        {
            var r = await _mb.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = tok,
                RequestStartDateTime = StudioTime.DateFilter(start),
                RequestEndDateTime = StudioTime.DateFilter(end),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestClientId = viewer?.MindbodyClientId,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        }, MaxClassPages, ct);

        var nowWall = StudioTime.ToWallClock(_time.GetUtcNow(), zone);
        var items = new List<ClassDto>();
        foreach (var c in classes)
        {
            if (!IsAttendable(c, nowWall, viewer != null, out _)) continue;
            var dto = ToDto(c, zone);
            if (dto == null) continue;
            var day = DateOnly.FromDateTime(StudioTime.ToWallClock(dto.StartTime, zone));
            if (day < start || day > end) continue;
            items.Add(dto);
        }
        items.Sort((a, b) => a.StartTime.CompareTo(b.StartTime));
        return new ClassListResponse { Items = items, TotalResults = total ?? classes.Count, IsTruncated = truncated };
    }

    /// <summary>What a shopper can attend: on offer, not cancelled, still ahead, with room left online.</summary>
    public static bool IsAttendable(Class c, DateTime nowWall, bool viewerKnown, out string reason)
    {
        reason = string.Empty;
        if (c.Active == false) { reason = "This class is not open for booking."; return false; }
        if (c.IsCanceled == true) { reason = "This class has been cancelled."; return false; }
        if (c.StartDateTime is { } s && s.DateTime <= nowWall) { reason = "This class has already started."; return false; }
        if (viewerKnown && c.IsAvailable == false) { reason = "You cannot book this class."; return false; }
        if (c.MaxCapacity.HasValue && c.TotalBooked.HasValue && c.TotalBooked >= c.MaxCapacity) { reason = "This class is full."; return false; }
        if (c.WebCapacity == 0) { reason = "This class cannot be booked online."; return false; }
        if (c.WebCapacity.HasValue && c.WebBooked.HasValue && c.WebBooked >= c.WebCapacity) { reason = "This class is full."; return false; }
        return true;
    }

    public static ClassDto? ToDto(Class c, TimeZoneInfo zone)
    {
        var start = StudioTime.FromMindbody(c.StartDateTime, zone);
        var end = StudioTime.FromMindbody(c.EndDateTime, zone);
        if (c.Id == null || start == null || end == null) return null;
        int? spots = null;
        if (c.MaxCapacity.HasValue && c.TotalBooked.HasValue) spots = Math.Max(0, c.MaxCapacity.Value - c.TotalBooked.Value);
        if (c.WebCapacity.HasValue && c.WebBooked.HasValue)
        {
            var web = Math.Max(0, c.WebCapacity.Value - c.WebBooked.Value);
            spots = spots.HasValue ? Math.Min(spots.Value, web) : web;
        }
        return new ClassDto
        {
            ClassId = c.Id.Value,
            Name = c.ClassDescription?.Name,
            StartTime = start.Value,
            EndTime = end.Value,
            LocationId = c.Location?.Id,
            LocationName = c.Location?.Name,
            Trainer = c.Staff?.DisplayName ?? c.Staff?.Name ?? JoinName(c.Staff?.FirstName, c.Staff?.LastName),
            SpotsLeft = spots,
        };
    }

    private static string? JoinName(string? a, string? b)
    {
        var n = $"{a} {b}".Trim();
        return n.Length == 0 ? null : n;
    }

    /// <summary>Re-reads one class from the timetable (a date range is needed for Mindbody to find it).</summary>
    public async Task<Class?> FindClassAsync(int classId, bool shopperView, string? viewerClientId, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = StudioTime.Today(_time, zone);
        var (classes, _, truncated) = await _mb.PagedAsync<Class>(async (tok, limit, offset, c) =>
        {
            var r = await _mb.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = tok,
                RequestClassIds = [classId],
                RequestStartDateTime = StudioTime.DateFilter(today.AddDays(-1)),
                RequestEndDateTime = StudioTime.DateFilter(today.AddDays(MaxSlotDays)),
                RequestHideCanceledClasses = shopperView,
                RequestSchedulingWindow = shopperView,
                RequestClientId = viewerClientId,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        }, 2, ct);
        return classes.FirstOrDefault(c => c.Id == classId);
    }

    // ---- session times -------------------------------------------------------------------

    public async Task<SlotListResponse> ListSlotsAsync(int? sessionTypeId, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        if (sessionTypeId == null) throw StudioException.BadRequest("'sessionTypeId' is required.");
        if (from == null || to == null) throw StudioException.BadRequest("'from' and 'to' dates are required.");
        if (to < from) throw StudioException.BadRequest("'from' must not be after 'to'.");
        var days = to.Value.DayNumber - from.Value.DayNumber + 1;
        if (days > MaxSlotDays) throw StudioException.BadRequest($"The range may cover at most {MaxSlotDays} days.");

        var zone = await _lookups.GetZoneAsync(ct);
        var type = (await _lookups.GetSessionTypesAsync(ct)).FirstOrDefault(t => t.Id == sessionTypeId);
        if (type == null) throw StudioException.NotFound("That session type is not offered.");

        var starts = await GetStartTimesAsync(sessionTypeId.Value, ct);
        var minutes = SessionMinutes(type);
        var items = new List<SlotDto>();
        for (var d = from.Value; d <= to.Value; d = d.AddDays(1))
        {
            foreach (var t in starts)
            {
                var wall = d.ToDateTime(t);
                var start = StudioTime.FromWallClock(wall, zone);
                if (start == null) continue;   // does not exist on a spring-forward day
                var end = StudioTime.FromWallClock(wall.AddMinutes(minutes), zone) ?? start.Value.AddMinutes(minutes);
                items.Add(new SlotDto { StartTime = start.Value, EndTime = end });
            }
        }
        return new SlotListResponse { SessionTypeId = sessionTypeId.Value, Items = items, IsTruncated = false };
    }

    public static int SessionMinutes(SessionType t) => t.DefaultTimeLength ?? t.StaffTimeLength ?? 60;

    /// <summary>The times of day a session of this type can start (the studio's start grid).</summary>
    public async Task<List<TimeOnly>> GetStartTimesAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await _mb.ReadAsync((tok, o, c) => _mb.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = tok,
            RequestSessionTypeIds = [sessionTypeId],
        }, o, c), ct);
        var raw = r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                  ?? new List<string>();
        var result = new SortedSet<TimeOnly>();
        foreach (var s in raw)
        {
            if (TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) result.Add(t);
            else if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) result.Add(TimeOnly.FromDateTime(dt));
            else throw new StudioException(503, "upstream_format", "The studio sent session times in an unexpected format.");
        }
        return result.ToList();
    }

    // ---- trainers ------------------------------------------------------------------------

    public async Task<TrainerListResponse> ListTrainersAsync(CancellationToken ct)
    {
        var (staff, total, truncated) = await _mb.PagedAsync<Staff>(async (tok, limit, offset, c) =>
        {
            var r = await _mb.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = tok,
                RequestIncludeInactive = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        }, 50, ct);

        var items = staff
            .Where(s => s.Id != null && (s.ClassTeacher == true || s.AppointmentInstructor == true))
            .Select(s => new TrainerDto
            {
                Id = s.Id!.Value,
                FirstName = s.FirstName,
                LastName = s.LastName,
                DisplayName = s.DisplayName ?? JoinName(s.FirstName, s.LastName),
                Email = s.Email,
                MobilePhone = s.MobilePhone,
                HomePhone = s.HomePhone,
                WorkPhone = s.WorkPhone,
                Address = s.Address,
                City = s.City,
                State = s.State,
                PostalCode = s.PostalCode,
                Country = s.Country,
                ImageUrl = s.ImageUrl,
                Bio = s.Bio,
                Active = s.Active == true,
                ClassTeacher = s.ClassTeacher == true,
                AppointmentInstructor = s.AppointmentInstructor == true,
            }).ToList();
        return new TrainerListResponse { Items = items, TotalResults = items.Count, IsTruncated = truncated };
    }

    // ---- availability (used by the appointment booking check) -----------------------------

    public async Task<List<Availability>> GetAvailabilityAsync(int sessionTypeId, int locationId, long? staffId, DateOnly day, CancellationToken ct)
    {
        var (items, _, truncated) = await _mb.PagedAsync<Availability>(async (tok, limit, offset, c) =>
        {
            var r = await _mb.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = tok,
                RequestSessionTypeIds = [sessionTypeId],
                RequestLocationIds = [locationId],
                RequestStaffIds = staffId == null ? null : [staffId.Value],
                RequestStartDate = StudioTime.DateFilter(day),
                RequestEndDate = StudioTime.DateFilter(day),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        }, 5, ct);
        // fail closed: an incomplete read must not pass the check
        if (truncated) throw new StudioException(503, "upstream_incomplete", "Trainer availability could not be verified.");
        return items;
    }
}
