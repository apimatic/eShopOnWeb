using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClassApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public record StudioClassDto(int ClassId, string? Name, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? LocationId, string? LocationName, string? TrainerName, int? SpotsLeft);

public record StudioClassListDto(IReadOnlyList<StudioClassDto> Classes, bool Truncated);

/// <summary>Feature 1, plus the class look-ups the booking features need.</summary>
public class StudioClassService
{
    public const int MaxRangeDays = 3660;
    private const int WindowDays = 31;

    private readonly MindbodyGateway _gateway;
    private readonly StudioClock _clock;

    public StudioClassService(MindbodyGateway gateway, StudioClock clock)
    {
        _gateway = gateway;
        _clock = clock;
    }

    /// <summary>Classes shoppers can attend between two studio-local days (inclusive).</summary>
    public async Task<StudioClassListDto> ListAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var today = DateOnly.FromDateTime(StudioClock.ToStudio(_clock.UtcNow, zone).DateTime);

        var first = from ?? today;
        var last = to ?? (from.HasValue ? first.AddDays(7) : today.AddDays(7));
        if (last < first)
            throw StudioException.BadRequest("invalid_range", "'from' must not be after 'to'.");
        if (last.DayNumber - first.DayNumber > MaxRangeDays)
            throw StudioException.BadRequest("range_too_large", $"The range may not be longer than {MaxRangeDays} days.");

        var now = _clock.UtcNow;
        var byId = new Dictionary<int, Class>();
        var truncated = false;

        for (var start = first; start <= last; start = start.AddDays(WindowDays))
        {
            var end = start.AddDays(WindowDays - 1) < last ? start.AddDays(WindowDays - 1) : last;
            var windowStart = StudioClock.FromWallClock(start.ToDateTime(TimeOnly.MinValue), zone);
            var windowEnd = StudioClock.FromWallClock(end.ToDateTime(new TimeOnly(23, 59, 59)), zone);

            var (items, cut) = await _gateway.PageAllAsync(
                (token, offset, limit, c) => _gateway.Client.ClassApi.GetClasses(new GetClassesOperationRequest
                {
                    SiteId = _gateway.SiteId,
                    Authorization = token,
                    RequestStartDateTime = windowStart,
                    RequestEndDateTime = windowEnd,
                    RequestHideCanceledClasses = true,
                    RequestSchedulingWindow = true,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: c),
                r => r.Classes,
                r => r.PaginationResponse,
                ct);
            truncated |= cut;

            foreach (var c in items)
                if (c.Id.HasValue) byId[c.Id.Value] = c;
        }

        var shown = byId.Values
            .Where(c => IsOfferedToShoppers(c, now, zone))
            .Select(c => (Class: c, Start: StudioClock.FromProvider(c.StartDateTime!.Value, zone)))
            .Where(x => DateOnly.FromDateTime(x.Start.DateTime) >= first && DateOnly.FromDateTime(x.Start.DateTime) <= last)
            .OrderBy(x => x.Start)
            .Select(x => ToDto(x.Class, zone))
            .ToList();

        return new StudioClassListDto(shown, truncated);
    }

    /// <summary>What a shopper may attend: on the timetable, not cancelled, bookable online, not started, with room.</summary>
    public static bool IsOfferedToShoppers(Class c, DateTimeOffset now, TimeZoneInfo zone) =>
        c.Id.HasValue
        && c.StartDateTime.HasValue && c.EndDateTime.HasValue
        && c.IsCanceled != true
        && c.Active != false
        && c.IsAvailable != false
        && StudioClock.FromProvider(c.StartDateTime.Value, zone) > now
        && !IsFull(c);

    public static bool IsFull(Class c) => c.MaxCapacity.HasValue && c.MaxCapacity.Value > 0
        && (c.TotalBooked ?? 0) >= c.MaxCapacity.Value;

    /// <summary>What an administrator may place a shopper in: any class in the timetable that is not cancelled, over or full.</summary>
    public static bool IsOpenToStaff(Class c, DateTimeOffset now, TimeZoneInfo zone) =>
        c.Id.HasValue && c.StartDateTime.HasValue && c.EndDateTime.HasValue
        && c.IsCanceled != true && StudioClock.FromProvider(c.StartDateTime.Value, zone) > now && !IsFull(c);

    public static StudioClassDto ToDto(Class c, TimeZoneInfo zone)
    {
        var staff = c.Staff;
        var trainer = staff?.DisplayName ?? staff?.Name
            ?? (staff == null ? null : string.Join(' ', new[] { staff.FirstName, staff.LastName }.Where(s => !string.IsNullOrWhiteSpace(s))));
        int? left = c.MaxCapacity.HasValue ? Math.Max(0, c.MaxCapacity.Value - (c.TotalBooked ?? 0)) : null;
        return new StudioClassDto(c.Id!.Value, c.ClassDescription?.Name,
            StudioClock.FromProvider(c.StartDateTime!.Value, zone), StudioClock.FromProvider(c.EndDateTime!.Value, zone),
            c.Location?.Id, c.Location?.Name, string.IsNullOrWhiteSpace(trainer) ? null : trainer, left);
    }

    /// <summary>The class with this id from the timetable, or null. A cut or failed read is an error, never "absent".</summary>
    public async Task<Class?> FindAsync(int classId, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var today = StudioClock.ToStudio(_clock.UtcNow, zone).DateTime.Date;
        var start = StudioClock.FromWallClock(today, zone);
        var end = StudioClock.FromWallClock(today.AddDays(MaxRangeDays), zone);

        var (items, cut) = await _gateway.PageAllAsync(
            (token, offset, limit, c) => _gateway.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestClassIds = new[] { classId },
                RequestStartDateTime = start,
                RequestEndDateTime = end,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c),
            r => r.Classes,
            r => r.PaginationResponse,
            ct);

        var found = items.FirstOrDefault(c => c.Id == classId);
        if (found == null && cut)
            throw new StudioException(424, "studio_unavailable", "The class could not be looked up right now.");
        return found;
    }
}
