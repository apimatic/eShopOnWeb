using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public record StudioLocationDto(int? Id, string? Name);

public record StudioClassDto(int ClassId, string? Name, DateTimeOffset StartTime, DateTimeOffset EndTime,
    StudioLocationDto? Location, string? Instructor, int? SpotsLeft);

public record StudioClassListDto(IReadOnlyList<StudioClassDto> Classes, bool Truncated, DateOnly? NextFrom);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotListDto(int SessionTypeId, string? SessionTypeName, IReadOnlyList<StudioSlotDto> Slots);

public record StudioTrainerDto(long? Id, string? FirstName, string? LastName, string? DisplayName, bool? Active,
    string? Email, string? HomePhone, string? MobilePhone, string? WorkPhone,
    string? Address, string? City, string? State, string? PostalCode, string? Country);

public record StudioTrainerListDto(IReadOnlyList<StudioTrainerDto> Trainers, bool Truncated, int? NextOffset);

/// <summary>The reads: classes, session times, trainers, and the lookups the booking code validates against.</summary>
public class StudioCatalogService
{
    private const int PageSize = 100;
    private const int MaxPagesPerWindow = 20;
    private const int WindowDays = 31;
    private const int MaxClassRangeDays = 366;
    private const int MaxSlotRangeDays = 731;

    private readonly MindbodyGateway _gateway;
    private readonly SiteClock _clock;

    public StudioCatalogService(MindbodyGateway gateway, SiteClock clock)
    {
        _gateway = gateway;
        _clock = clock;
    }

    // ---------------------------------------------------------------- classes

    public async Task<StudioClassListDto> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var today = await _clock.TodayAsync(ct);
        var start = from ?? today;
        var end = to ?? (from is null ? today.AddDays(7) : start.AddDays(7));
        if (end < start) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber >= MaxClassRangeDays)
            throw StudioException.BadRequest($"The range may span at most {MaxClassRangeDays} days.");

        var now = _gateway.Time.GetUtcNow();
        var found = new Dictionary<int, StudioClassDto>();
        var truncated = false;
        DateOnly? nextFrom = null;

        for (var windowStart = start; windowStart <= end; windowStart = windowStart.AddDays(WindowDays))
        {
            var windowEnd = windowStart.AddDays(WindowDays - 1) < end ? windowStart.AddDays(WindowDays - 1) : end;
            var offset = 0;
            for (var page = 0; ; page++)
            {
                if (page >= MaxPagesPerWindow)
                {
                    truncated = true;
                    nextFrom = windowStart;
                    break;
                }
                var response = await _gateway.ReadAsync((token, options, c) => _gateway.Client.ClassApi.GetClasses(
                    new GetClassesOperationRequest
                    {
                        SiteId = _gateway.SiteId,
                        Authorization = token,
                        RequestStartDateTime = AsDate(windowStart, zone),
                        RequestEndDateTime = AsDate(windowEnd, zone),
                        RequestHideCanceledClasses = true,
                        RequestSchedulingWindow = true,
                        RequestLimit = PageSize,
                        RequestOffset = offset,
                    }, options, c), ct);
                var classes = response.Classes ?? [];
                foreach (var cls in classes)
                {
                    var dto = ToAttendableDto(cls, zone, now);
                    if (dto is null) continue;
                    var localDate = DateOnly.FromDateTime(dto.StartTime.DateTime);
                    if (localDate < start || localDate > end) continue;
                    found[dto.ClassId] = dto;
                }
                offset += classes.Count;
                var total = response.PaginationResponse?.TotalResults;
                if (classes.Count == 0 || (total is not null && offset >= total)) break;
            }
        }

        return new StudioClassListDto(found.Values.OrderBy(c => c.StartTime).ThenBy(c => c.ClassId).ToList(), truncated, nextFrom);
    }

    /// <summary>
    /// The class, or null when the timetable has no such class. Mindbody looks classes up within a date range
    /// (today only when none is sent), so the timetable is searched forward from today one window at a time.
    /// </summary>
    public async Task<Class?> FindClassAsync(int classId, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var today = await _clock.TodayAsync(ct);
        for (var windowStart = today; windowStart < today.AddDays(MaxClassRangeDays); windowStart = windowStart.AddDays(WindowDays))
        {
            var windowEnd = windowStart.AddDays(WindowDays - 1);
            var response = await _gateway.ReadAsync((token, options, c) => _gateway.Client.ClassApi.GetClasses(
                new GetClassesOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    RequestClassIds = [classId],
                    RequestStartDateTime = AsDate(windowStart, zone),
                    RequestEndDateTime = AsDate(windowEnd, zone),
                    RequestHideCanceledClasses = false,
                    RequestSchedulingWindow = false,
                    RequestLimit = PageSize,
                }, options, c), ct);
            var match = response.Classes?.FirstOrDefault(c => c.Id == classId);
            if (match is not null) return match;
        }
        return null;
    }

    public StudioClassDto? ToAttendableDto(Class cls, TimeZoneInfo zone, DateTimeOffset now)
    {
        if (cls.Id is null || cls.StartDateTime is null || cls.EndDateTime is null) return null;
        if (!IsAttendable(cls)) return null;
        var start = SiteClock.FromWire(cls.StartDateTime.Value, zone);
        var end = SiteClock.FromWire(cls.EndDateTime.Value, zone);
        if (start <= now) return null;   // already under way or over
        return ToDto(cls, start, end);
    }

    public static StudioClassDto ToDto(Class cls, DateTimeOffset start, DateTimeOffset end)
    {
        int? left = cls.MaxCapacity is null ? null : Math.Max(0, cls.MaxCapacity.Value - (cls.TotalBooked ?? 0));
        return new StudioClassDto(cls.Id!.Value, cls.ClassDescription?.Name, start, end,
            cls.Location is null ? null : new StudioLocationDto(cls.Location.Id, cls.Location.Name),
            cls.Staff?.DisplayName ?? cls.Staff?.Name ?? cls.Staff?.FirstName, left);
    }

    /// <summary>A class a shopper may attend: shown to clients, not cancelled, bookable by a client, with a place left.</summary>
    public static bool IsAttendable(Class cls) =>
        cls.Active != false
        && cls.IsCanceled != true
        && cls.IsAvailable != false
        && !(cls.MaxCapacity is not null && (cls.TotalBooked ?? 0) >= cls.MaxCapacity.Value);

    // ---------------------------------------------------------------- session types and times

    public async Task<SessionType?> FindSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var offset = 0;
        for (var page = 0; page < MaxPagesPerWindow; page++)
        {
            var response = await _gateway.ReadAsync((token, options, c) => _gateway.Client.SiteApi.GetSessionTypes(
                new GetSessionTypesOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    RequestOnlineOnly = true,
                    RequestLimit = PageSize,
                    RequestOffset = offset,
                }, options, c), ct);
            var types = response.SessionTypes ?? [];
            // one-to-one sessions only: the studio's class and enrollment types are booked as classes
            var match = types.FirstOrDefault(t => t.Id == sessionTypeId && string.Equals(t.Type?.ToString(), "Appointment", StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
            offset += types.Count;
            var total = response.PaginationResponse?.TotalResults;
            if (types.Count == 0 || (total is not null && offset >= total)) break;
        }
        return null;
    }

    /// <summary>The time-of-day grid a session type may start on (not trainer availability).</summary>
    public async Task<IReadOnlyList<TimeSpan>> GetStartGridAsync(int sessionTypeId, CancellationToken ct)
    {
        var response = await _gateway.ReadAsync((token, options, c) => _gateway.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId],
            }, options, c), ct);
        var entry = response.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId);
        var times = new SortedSet<TimeSpan>();
        foreach (var text in entry?.ActiveSessionTimes ?? [])
        {
            if (TryParseTimeOfDay(text, out var t)) times.Add(t);
        }
        return times.ToList();
    }

    public async Task<StudioSlotListDto> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (to < from) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber >= MaxSlotRangeDays)
            throw StudioException.BadRequest($"The range may span at most {MaxSlotRangeDays} days.");
        var type = await FindSessionTypeAsync(sessionTypeId, ct)
            ?? throw StudioException.NotFound($"The studio offers no session type {sessionTypeId} for online booking.");
        var grid = await GetStartGridAsync(sessionTypeId, ct);
        var zone = await _clock.GetZoneAsync(ct);
        var length = TimeSpan.FromMinutes(type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : 60);
        var now = _gateway.Time.GetUtcNow();

        var slots = new List<StudioSlotDto>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var time in grid)
            {
                var wall = day.ToDateTime(TimeOnly.FromTimeSpan(time));
                var start = SiteClock.FromLocal(wall, zone);
                if (start <= now) continue;
                var end = SiteClock.FromLocal(wall + length, zone);
                slots.Add(new StudioSlotDto(start, end));
            }
        }
        return new StudioSlotListDto(sessionTypeId, type.Name, slots);
    }

    public static bool TryParseTimeOfDay(string? text, out TimeSpan time)
    {
        time = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.NoCurrentDateDefault, out var dt))
        {
            time = dt.TimeOfDay;
            return true;
        }
        return TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out time);
    }

    // ---------------------------------------------------------------- locations, referral types

    public async Task<bool> LocationExistsAsync(int locationId, CancellationToken ct)
    {
        var offset = 0;
        for (var page = 0; page < MaxPagesPerWindow; page++)
        {
            var response = await _gateway.ReadAsync((token, options, c) => _gateway.Client.SiteApi.GetLocations(
                new GetLocationsOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    RequestLimit = PageSize,
                    RequestOffset = offset,
                }, options, c), ct);
            var locations = response.Locations ?? [];
            if (locations.Any(l => l.Id == locationId)) return true;
            offset += locations.Count;
            var total = response.PaginationResponse?.TotalResults;
            if (locations.Count == 0 || (total is not null && offset >= total)) break;
        }
        return false;
    }

    public async Task<string?> MatchReferralTypeAsync(string referredBy, CancellationToken ct)
    {
        var response = await _gateway.ReadAsync((token, options, c) => _gateway.Client.ClientApi.GetClientReferralTypes(
            new MindbodyPublicApi.Requests.ClientApi.GetClientReferralTypesOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
            }, options, c), ct);
        return response.ReferralTypes?.FirstOrDefault(r => string.Equals(r, referredBy.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    // ---------------------------------------------------------------- trainers

    public async Task<StudioTrainerListDto> ListTrainersAsync(CancellationToken ct)
    {
        var staff = new List<Staff>();
        var offset = 0;
        var truncated = false;
        int? nextOffset = null;
        for (var page = 0; ; page++)
        {
            if (page >= MaxPagesPerWindow)
            {
                truncated = true;
                nextOffset = offset;
                break;
            }
            var response = await _gateway.ReadAsync((token, options, c) => _gateway.Client.StaffApi.GetStaff(
                new GetStaffOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    RequestLimit = PageSize,
                    RequestOffset = offset,
                }, options, c), ct);
            var members = response.StaffMembers ?? [];
            staff.AddRange(members);
            offset += members.Count;
            var total = response.PaginationResponse?.TotalResults;
            if (members.Count == 0 || (total is not null && offset >= total)) break;
        }

        // Everyone who teaches: with no teaching flag set anywhere, every staff member counts.
        var anyFlag = staff.Any(s => s.ClassTeacher is not null || s.AppointmentInstructor is not null);
        var trainers = staff.Where(s => !anyFlag || s.ClassTeacher == true || s.AppointmentInstructor == true).ToList();

        // Without enough viewing permission Mindbody hides every contact field; do not present that as complete.
        if (trainers.Count > 0 && trainers.All(t => !HasContact(t)))
            throw new StudioException(System.Net.HttpStatusCode.FailedDependency,
                "The studio user is not permitted to view staff contact details.");

        var dtos = trainers.Select(t => new StudioTrainerDto(t.Id, t.FirstName, t.LastName, t.DisplayName, t.Active,
            t.Email, t.HomePhone, t.MobilePhone, t.WorkPhone, t.Address, t.City, t.State, t.PostalCode, t.Country)).ToList();
        return new StudioTrainerListDto(dtos, truncated, nextOffset);
    }

    private static bool HasContact(Staff s) =>
        !string.IsNullOrWhiteSpace(s.Email) || !string.IsNullOrWhiteSpace(s.HomePhone) || !string.IsNullOrWhiteSpace(s.MobilePhone)
        || !string.IsNullOrWhiteSpace(s.WorkPhone) || !string.IsNullOrWhiteSpace(s.Address) || !string.IsNullOrWhiteSpace(s.City);

    // ---------------------------------------------------------------- helpers

    /// <summary>
    /// A calendar day as the value Mindbody compares by date: midnight at the studio. A midnight in any other
    /// offset is converted to the studio's time and can land on the previous day.
    /// </summary>
    public static DateTimeOffset AsDate(DateOnly day, TimeZoneInfo zone) => SiteClock.FromLocal(day.ToDateTime(TimeOnly.MinValue), zone);
}
