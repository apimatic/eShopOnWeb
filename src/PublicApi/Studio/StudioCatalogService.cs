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

namespace Microsoft.eShopWeb.PublicApi.Studio;

public record StudioClassDto(int Id, string? Name, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? LocationId, string? LocationName, string? Trainer, int? SpotsLeft);

public record StudioSlotDto(int SessionTypeId, DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioTrainerDto(long? Id, string? FirstName, string? LastName, string? DisplayName, string? Bio,
    string? ImageUrl, bool? Active, bool? ClassTeacher, bool? AppointmentInstructor, string? Email, string? Address,
    string? City, string? State, string? PostalCode, string? Country, string? HomePhone, string? MobilePhone,
    string? WorkPhone);

/// <summary>The studio's read side: classes, session times and trainers.</summary>
public class StudioCatalogService
{
    public const int PageSize = 200;
    public const int MaxPages = 100;
    public const int MaxSpanDays = 366;

    private readonly MindbodyGateway _gateway;
    private readonly SiteClock _clock;

    public StudioCatalogService(MindbodyGateway gateway, SiteClock clock)
    {
        _gateway = gateway;
        _clock = clock;
    }

    /// <summary>
    /// Walks every page of a list. A list that cannot be read to its end is an error, never a silently short answer.
    /// </summary>
    public async Task<List<T>> PageAllAsync<TPage, T>(Func<int, int, Task<TPage>> fetch,
        Func<TPage, IReadOnlyList<T>?> items, Func<TPage, int?> total)
    {
        var all = new List<T>();
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var response = await fetch(offset, PageSize).ConfigureAwait(false);
            var batch = items(response);
            if (batch is null || batch.Count == 0)
                return all;
            all.AddRange(batch);
            offset += batch.Count;
            var totalResults = total(response);
            if (totalResults is not null && offset >= totalResults)
                return all;
            if (totalResults is null && batch.Count < PageSize)
                return all;
        }

        throw new StudioException(502, "The studio list is too long to be read in full.");
    }

    public async Task<IReadOnlyList<StudioClassDto>> GetClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var zone = await _clock.ZoneAsync(ct).ConfigureAwait(false);
        var start = from ?? SiteClock.Today(zone);
        var end = to ?? start.AddDays(7);
        ValidateRange(start, end);

        var classes = await PageAllAsync(
            (offset, limit) => _gateway.ReadAsync((token, opts, c) => _gateway.Client.ClassApi.GetClasses(
                new GetClassesOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    RequestStartDateTime = SiteClock.DateParam(start, zone),
                    RequestEndDateTime = SiteClock.DateParam(end, zone),
                    RequestHideCanceledClasses = true,
                    RequestSchedulingWindow = true,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, opts, c), ct),
            r => r.Classes,
            r => r.PaginationResponse?.TotalResults).ConfigureAwait(false);

        return classes
            .Where(IsAttendable)
            .Where(c => c.StartDateTime is not null && c.EndDateTime is not null)
            .Select(c => (Class: c, Start: SiteClock.Wall(c.StartDateTime!.Value)))
            .Where(x => DateOnly.FromDateTime(x.Start) >= start && DateOnly.FromDateTime(x.Start) <= end)
            .GroupBy(x => x.Class.Id)
            .Select(g => g.First())
            .OrderBy(x => x.Start)
            .Select(x => ToDto(x.Class, zone))
            .Where(c => c.StartTime > DateTimeOffset.UtcNow) // a class that has started can no longer be attended
            .ToList();
    }

    /// <summary>A class a shopper can attend: on, shown to clients, and bookable online.</summary>
    public static bool IsAttendable(Class c) =>
        c.Id is not null && c.IsCanceled != true && c.Active != false && c.IsAvailable != false;

    public static StudioClassDto ToDto(Class c, TimeZoneInfo zone) => new(
        c.Id!.Value,
        c.ClassDescription?.Name,
        SiteClock.ToSite(c.StartDateTime!.Value, zone),
        SiteClock.ToSite(c.EndDateTime!.Value, zone),
        c.Location?.Id,
        c.Location?.Name,
        c.Staff?.DisplayName ?? c.Staff?.Name ?? string.Join(' ', new[] { c.Staff?.FirstName, c.Staff?.LastName }.Where(s => !string.IsNullOrWhiteSpace(s))),
        c.MaxCapacity is null ? null : Math.Max(0, c.MaxCapacity.Value - (c.TotalBooked ?? 0)));

    public static void ValidateRange(DateOnly from, DateOnly to)
    {
        if (to < from)
            throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber >= MaxSpanDays)
            throw StudioException.BadRequest($"The range may cover at most {MaxSpanDays} days.");
    }

    public async Task<IReadOnlyList<StudioSlotDto>> GetSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        ValidateRange(from, to);
        var zone = await _clock.ZoneAsync(ct).ConfigureAwait(false);

        var types = await PageAllAsync(
            (offset, limit) => _gateway.ReadAsync((token, opts, c) => _gateway.Client.SiteApi.GetSessionTypes(
                new GetSessionTypesOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, opts, c), ct),
            r => r.SessionTypes,
            r => r.PaginationResponse?.TotalResults).ConfigureAwait(false);

        var type = types.FirstOrDefault(t => t.Id == sessionTypeId)
            ?? throw StudioException.NotFound($"Session type {sessionTypeId} does not exist.");
        var minutes = type.DefaultTimeLength ?? type.StaffTimeLength;
        if (minutes is null or <= 0)
            throw StudioException.Unprocessable($"Session type {sessionTypeId} has no duration, so it cannot be offered as a session.");

        var response = await _gateway.ReadAsync((token, opts, c) => _gateway.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestSessionTypeIds = new List<int> { sessionTypeId },
                RequestLimit = PageSize,
            }, opts, c), ct).ConfigureAwait(false);

        // The per-type list is complete on any page; the flat list is paged, so it is only a fallback.
        var raw = response.SessionTypeActiveSessionTimes?.FirstOrDefault(t => t.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
            ?? response.SessionTypeActiveSessionTimes?.FirstOrDefault()?.ActiveSessionTimes
            ?? response.ActiveSessionTimes
            ?? new List<string>();

        var times = new List<TimeSpan>();
        foreach (var s in raw)
        {
            if (!TryParseTimeOfDay(s, out var t))
                throw new StudioException(502, "The studio returned a session time that could not be read.");
            times.Add(t);
        }

        times.Sort();
        var length = TimeSpan.FromMinutes(minutes!.Value);
        var result = new List<StudioSlotDto>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var t in times.Distinct())
            {
                var startWall = day.ToDateTime(TimeOnly.FromTimeSpan(t));
                var start = SiteClock.ToSite(startWall, zone);
                var end = SiteClock.ToSite(startWall + length, zone);
                result.Add(new StudioSlotDto(sessionTypeId, start, end));
            }
        }

        return result;
    }

    public static bool TryParseTimeOfDay(string? value, out TimeSpan time)
    {
        time = default;
        if (string.IsNullOrWhiteSpace(value))
            return false;
        if (TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out time) && time >= TimeSpan.Zero && time < TimeSpan.FromDays(1))
            return true;
        if (DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.NoCurrentDateDefault, out var dt))
        {
            time = dt.TimeOfDay;
            return true;
        }

        return false;
    }

    public async Task<IReadOnlyList<StudioTrainerDto>> GetTrainersAsync(CancellationToken ct)
    {
        var staff = await PageAllAsync(
            (offset, limit) => _gateway.ReadAsync((token, opts, c) => _gateway.Client.StaffApi.GetStaff(
                new GetStaffOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, opts, c), ct),
            r => r.StaffMembers,
            r => r.PaginationResponse?.TotalResults).ConfigureAwait(false);

        return staff
            .GroupBy(s => s.Id)
            .Select(g => g.First())
            .Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName, s.Bio, s.ImageUrl, s.Active,
                s.ClassTeacher, s.AppointmentInstructor, s.Email, s.Address, s.City, s.State, s.PostalCode, s.Country,
                s.HomePhone, s.MobilePhone, s.WorkPhone))
            .ToList();
    }
}
