using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public record StudioClassDto(int Id, string? Name, string StartTime, string EndTime, int? LocationId, string? LocationName,
    string? Instructor, int? SpotsLeft);

public record StudioClassListResponse(IReadOnlyList<StudioClassDto> Classes, bool Truncated, int? Total, string From, string To);

public record StudioSlotDto(string StartTime, string EndTime);

public record StudioSlotListResponse(int SessionTypeId, string? SessionTypeName, IReadOnlyList<StudioSlotDto> Slots, bool Truncated);

public record StudioTrainerDto(long? Id, string? FirstName, string? LastName, string? Name, string? DisplayName, string? Email,
    string? MobilePhone, string? HomePhone, string? WorkPhone, string? Address, string? City, string? State,
    string? PostalCode, string? Country, bool? Active, bool? AppointmentInstructor, bool? ClassTeacher, bool? IsMale,
    string? Bio, string? ImageUrl);

public record StudioTrainerListResponse(IReadOnlyList<StudioTrainerDto> Trainers, bool Truncated, int? Total);

/// <summary>Reads: classes, session times, trainers.</summary>
public class StudioCatalog
{
    public const int MaxRangeDays = 31;
    private const int FallbackSessionMinutes = 60;
    private const int MaxSlots = 5000;

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodyGateway _gateway;
    private readonly StudioReferenceData _reference;

    public StudioCatalog(MindbodyPublicApiClient client, MindbodyGateway gateway, StudioReferenceData reference)
    {
        _client = client;
        _gateway = gateway;
        _reference = reference;
    }

    public static (DateOnly From, DateOnly To) ParseRange(string? from, string? to, DateOnly today, int defaultSpanDays)
    {
        var f = from is null ? today : ParseDate(from, "from");
        var t = to is null ? f.AddDays(defaultSpanDays) : ParseDate(to, "to");
        if (t < f) throw new StudioException(400, "'to' must not be before 'from'.");
        if (t.DayNumber - f.DayNumber >= MaxRangeDays)
            throw new StudioException(400, $"The range may cover at most {MaxRangeDays} days.");
        return (f, t);
    }

    public static DateOnly ParseDate(string value, string name)
    {
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
            return DateOnly.FromDateTime(dto.DateTime);
        throw new StudioException(400, $"'{name}' must be a date such as 2026-12-31.");
    }

    // ---- classes -------------------------------------------------------------------------------------

    /// <summary>Reads classes for the days (site-local dates), all pages. Optionally a single class by id.</summary>
    public async Task<(List<Class> Classes, bool Truncated, int? Total)> FetchClassesAsync(
        DateOnly from, DateOnly to, int? classId, int? locationId, bool schedulingWindow, CancellationToken ct)
    {
        var all = new List<Class>();
        int? total = null;
        for (var page = 0; page < StudioReferenceData.PageGuard; page++)
        {
            var offset = all.Count;
            var response = await _gateway.StaffAsync("GetClasses", (token, c) => _client.ClassApi.GetClasses(
                new MindbodyPublicApi.Requests.ClassApi.GetClassesOperationRequest
                {
                    SiteId = _reference.SiteId,
                    Authorization = token,
                    RequestStartDateTime = StudioTime.DateArg(from),
                    RequestEndDateTime = StudioTime.DateArg(to),
                    RequestHideCanceledClasses = true,
                    RequestSchedulingWindow = schedulingWindow ? true : null,
                    RequestClassIds = classId is null ? null : [classId.Value],
                    RequestLocationIds = locationId is null ? null : [locationId.Value],
                    RequestOffset = offset,
                }, cancellationToken: c), ct);
            var items = response.Classes ?? [];
            all.AddRange(items);
            total = response.PaginationResponse?.TotalResults;
            if (items.Count == 0 || all.Count >= (total ?? 0)) return (all, false, total);
        }
        return (all, true, total);
    }

    public static bool IsAttendable(Class c, StudioTime time)
    {
        if (c.IsCanceled == true || c.Active == false || c.IsAvailable == false) return false;
        if (c.StartDateTime is null || c.EndDateTime is null || c.Id is null) return false;
        if (StudioTime.Wall(c.StartDateTime.Value) <= time.LocalNow) return false; // already started
        return SpotsLeft(c) is null or > 0;
    }

    public static int? SpotsLeft(Class c)
    {
        if (c.WebCapacity is > 0 && c.WebBooked is not null) return Math.Max(0, c.WebCapacity.Value - c.WebBooked.Value);
        if (c.MaxCapacity is > 0 && c.TotalBooked is not null) return Math.Max(0, c.MaxCapacity.Value - c.TotalBooked.Value);
        return null;
    }

    public async Task<StudioClassListResponse> ListClassesAsync(string? from, string? to, int? locationId, CancellationToken ct)
    {
        var time = await _reference.GetTimeAsync(ct);
        var (f, t) = ParseRange(from, to, time.Today, 7);
        if (locationId is not null)
            await EnsureLocationAsync(locationId.Value, ct);

        var (classes, truncated, total) = await FetchClassesAsync(f, t, null, locationId, true, ct);
        var list = classes
            .Where(c => IsAttendable(c, time))
            .OrderBy(c => StudioTime.Wall(c.StartDateTime!.Value))
            .Select(c => new StudioClassDto(
                c.Id!.Value, c.ClassDescription?.Name,
                time.Render(c.StartDateTime!.Value), time.Render(c.EndDateTime!.Value),
                c.Location?.Id, c.Location?.Name, c.Staff?.Name ?? c.Staff?.DisplayName, SpotsLeft(c)))
            .ToList();
        return new StudioClassListResponse(list, truncated, total, f.ToString("yyyy-MM-dd"), t.ToString("yyyy-MM-dd"));
    }

    public async Task EnsureLocationAsync(int locationId, CancellationToken ct)
    {
        var locations = await _reference.GetLocationsAsync(ct);
        if (!locations.Any(l => l.Id == locationId))
            throw new StudioException(400, $"Location {locationId} is not one of the studio's locations.");
    }

    // ---- session times -------------------------------------------------------------------------------

    public async Task<SessionType> GetAppointmentSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var types = await _reference.GetSessionTypesAsync(ct);
        var type = types.FirstOrDefault(s => s.Id == sessionTypeId);
        if (type is null || type.Type != MindbodyPublicApi.Models.Enums.Type1.Appointment)
            throw new StudioException(404, $"Session type {sessionTypeId} is not a session the studio offers.");
        return type;
    }

    public static int SessionMinutes(SessionType type) =>
        type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value
        : type.StaffTimeLength is > 0 ? type.StaffTimeLength.Value
        : FallbackSessionMinutes;

    /// <summary>The site-local times of day a session of this type can start at.</summary>
    public async Task<IReadOnlyList<TimeSpan>> GetStartTimesOfDayAsync(int sessionTypeId, CancellationToken ct)
    {
        var response = await _gateway.StaffAsync("GetActiveSessionTimes", (token, c) => _client.AppointmentApi.GetActiveSessionTimes(
            new MindbodyPublicApi.Requests.AppointmentApi.GetActiveSessionTimesOperationRequest
            {
                SiteId = _reference.SiteId,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId],
            }, cancellationToken: c), ct);

        var perType = response.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes;
        IReadOnlyList<string> strings;
        if (perType is not null)
            strings = perType;
        else if (response.PaginationResponse is { } p && (p.TotalResults ?? 0) <= (response.ActiveSessionTimes?.Count ?? 0))
            strings = response.ActiveSessionTimes ?? [];
        else
            throw new StudioException(503, "The session times could not be read completely.");

        var times = new SortedSet<TimeSpan>();
        foreach (var s in strings)
        {
            if (TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var ts) && ts >= TimeSpan.Zero && ts < TimeSpan.FromDays(1))
                times.Add(ts);
            else if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
                times.Add(dt.TimeOfDay);
        }
        return times.ToList();
    }

    public async Task<StudioSlotListResponse> ListSlotsAsync(int? sessionTypeId, string? from, string? to, CancellationToken ct)
    {
        if (sessionTypeId is null) throw new StudioException(400, "sessionTypeId is required.");
        if (from is null || to is null) throw new StudioException(400, "'from' and 'to' dates are required.");

        var time = await _reference.GetTimeAsync(ct);
        var (f, t) = ParseRange(from, to, time.Today, 0);
        var type = await GetAppointmentSessionTypeAsync(sessionTypeId.Value, ct);
        var minutes = SessionMinutes(type);
        var times = await GetStartTimesOfDayAsync(sessionTypeId.Value, ct);

        var now = time.LocalNow;
        var slots = new List<StudioSlotDto>();
        var truncated = false;
        for (var day = f; day <= t && !truncated; day = day.AddDays(1))
        {
            foreach (var tod in times)
            {
                var wall = day.ToDateTime(TimeOnly.MinValue).Add(tod);
                if (wall <= now || time.IsGap(wall)) continue;
                if (slots.Count >= MaxSlots) { truncated = true; break; }
                var start = time.ToInstant(wall);
                slots.Add(new StudioSlotDto(time.RenderInstant(start), time.RenderInstant(start.AddMinutes(minutes))));
            }
        }
        return new StudioSlotListResponse(sessionTypeId.Value, type.Name, slots, truncated);
    }

    // ---- trainers ------------------------------------------------------------------------------------

    public async Task<StudioTrainerListResponse> ListTrainersAsync(bool includeInactive, CancellationToken ct)
    {
        var all = new List<Staff>();
        int? total = null;
        for (var page = 0; page < StudioReferenceData.PageGuard; page++)
        {
            var offset = all.Count;
            var response = await _gateway.StaffAsync("GetStaff", (token, c) => _client.StaffApi.GetStaff(
                new MindbodyPublicApi.Requests.StaffApi.GetStaffOperationRequest
                {
                    SiteId = _reference.SiteId,
                    Authorization = token,
                    RequestIncludeInactive = includeInactive ? true : null,
                    RequestOffset = offset,
                }, cancellationToken: c), ct);
            var items = response.StaffMembers ?? [];
            all.AddRange(items);
            total = response.PaginationResponse?.TotalResults;
            if (items.Count == 0 || all.Count >= (total ?? 0))
                return new StudioTrainerListResponse(all.Select(ToDto).ToList(), false, total);
        }
        return new StudioTrainerListResponse(all.Select(ToDto).ToList(), true, total);
    }

    private static StudioTrainerDto ToDto(Staff s) => new(s.Id, s.FirstName, s.LastName, s.Name, s.DisplayName, s.Email,
        s.MobilePhone, s.HomePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Active,
        s.AppointmentInstructor, s.ClassTeacher, s.IsMale, s.Bio, s.ImageUrl);
}
