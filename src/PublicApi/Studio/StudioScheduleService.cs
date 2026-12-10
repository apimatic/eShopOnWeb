using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Reads the studio timetable: classes (features 1, 3, 6) and the times a session can start (feature 2).</summary>
public class StudioScheduleService
{
    public const int MaxClassRangeDays = 31;
    public const int MaxSlotRangeDays = 366;
    private const int ClassPageCap = 50;

    private readonly MindbodyGateway _gw;
    private readonly StudioSite _site;

    public StudioScheduleService(MindbodyGateway gateway, StudioSite site)
    {
        _gw = gateway;
        _site = site;
    }

    // ---- feature 1: classes ---------------------------------------------------------------------------------------

    public async Task<StudioClassListDto> ListClassesAsync(string? from, string? to, string? viewingClientId, CancellationToken ct)
    {
        var zone = await _site.GetZoneAsync(ct);
        var today = _site.Today(zone);
        var fromDay = ParseDay(from, "from") ?? today;
        var toDay = ParseDay(to, "to") ?? (ParseDay(from, "from") is null ? today.AddDays(7) : fromDay.AddDays(7));
        if (toDay < fromDay)
            throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (toDay.DayNumber - fromDay.DayNumber + 1 > MaxClassRangeDays)
            throw StudioException.BadRequest($"Ask for at most {MaxClassRangeDays} days at a time.");

        var windowStart = StudioSite.StartOfDay(fromDay, zone);
        var windowEnd = StudioSite.StartOfDay(toDay.AddDays(1), zone);   // exclusive

        var (classes, truncated) = await LoadClassesAsync(fromDay, toDay, zone, viewingClientId, schedulingWindowOnly: true, null, ct);
        var now = _site.UtcNow;

        var list = classes
            .Select(c => (Class: c, Start: StartOf(c, zone), End: EndOf(c, zone)))
            .Where(x => x.Start is not null && x.End is not null)
            .Where(x => x.Start >= windowStart && x.Start < windowEnd)
            .Where(x => IsOfferedToShoppers(x.Class, x.Start!.Value, zone, now, viewingClientId is not null))
            .OrderBy(x => x.Start)
            .Select(x => ToDto(x.Class, x.Start!.Value, x.End!.Value))
            .ToList();
        return new StudioClassListDto(list, truncated);
    }

    /// <summary>Reads classes from Mindbody for a range of days (widened by a day each side: only dates are compared).</summary>
    public async Task<(List<MindbodyPublicApi.Models.Class> Items, bool Truncated)> LoadClassesAsync(
        DateOnly fromDay, DateOnly toDay, TimeZoneInfo zone, string? viewingClientId, bool schedulingWindowOnly, IReadOnlyList<int>? classIds,
        CancellationToken ct)
    {
        var start = StudioSite.DateParam(fromDay.AddDays(-1), zone);
        var end = StudioSite.DateParam(toDay.AddDays(1), zone);
        return await _gw.ReadAllPagesAsync<MindbodyPublicApi.Models.Class>(async (token, options, offset, limit, c) =>
        {
            var r = await _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestStartDateTime = start,
                RequestEndDateTime = end,
                RequestHideCanceledClasses = schedulingWindowOnly ? true : null,
                RequestSchedulingWindow = schedulingWindowOnly ? true : null,
                RequestClassIds = classIds,
                RequestClientId = viewingClientId,
                RequestLimit = limit,
                RequestOffset = offset,
            }, options, c);
            return (r.Classes, r.PaginationResponse);
        }, ClassPageCap, ct);
    }

    /// <summary>Finds one class of the timetable by id, looking from today for a year ahead; null when there is none.</summary>
    public async Task<(MindbodyPublicApi.Models.Class? Class, DateTimeOffset Start, DateTimeOffset End, TimeZoneInfo Zone)> FindClassAsync(
        int classId, string? viewingClientId, bool schedulingWindowOnly, CancellationToken ct)
    {
        var zone = await _site.GetZoneAsync(ct);
        var today = _site.Today(zone);
        var (items, _) = await LoadClassesAsync(today, today.AddDays(366), zone, viewingClientId, schedulingWindowOnly,
            new[] { classId }, ct);
        var found = items.FirstOrDefault(c => c.Id == classId);
        if (found is null)
            return (null, default, default, zone);
        return (found, StartOf(found, zone) ?? default, EndOf(found, zone) ?? default, zone);
    }

    public static DateTimeOffset? StartOf(MindbodyPublicApi.Models.Class c, TimeZoneInfo zone) =>
        c.StartDateTime is { } s ? StudioSite.FromProvider(s, zone) : null;

    public static DateTimeOffset? EndOf(MindbodyPublicApi.Models.Class c, TimeZoneInfo zone) =>
        c.EndDateTime is { } e ? StudioSite.FromProvider(e, zone) : null;

    public static bool IsFull(MindbodyPublicApi.Models.Class c) =>
        (c.MaxCapacity is > 0 && c.TotalBooked >= c.MaxCapacity) ||
        (c.WebCapacity is > 0 && c.WebBooked >= c.WebCapacity);

    /// <summary>
    /// A class a shopper can attend: not cancelled, shown to clients, still ahead, inside its booking window,
    /// with a place left, and (when a client is viewing) one Mindbody says that client can book.
    /// </summary>
    public static bool IsOfferedToShoppers(MindbodyPublicApi.Models.Class c, DateTimeOffset start, TimeZoneInfo zone,
        DateTimeOffset now, bool forKnownClient)
    {
        if (c.Id is null || c.IsCanceled == true || c.Active != true)
            return false;
        if (start <= now)
            return false;
        if (IsFull(c))
            return false;
        if (c.BookingWindow?.EndDateTime is { } windowEnd && StudioSite.FromProvider(windowEnd, zone) < now)
            return false;
        if (c.BookingWindow?.StartDateTime is { } windowStart && StudioSite.FromProvider(windowStart, zone) > now)
            return false;
        if (forKnownClient && c.IsAvailable == false)
            return false;
        return true;
    }

    private static StudioClassDto ToDto(MindbodyPublicApi.Models.Class c, DateTimeOffset start, DateTimeOffset end)
    {
        int? spots = null;
        if (c.MaxCapacity is not null && c.TotalBooked is not null)
            spots = Math.Max(0, c.MaxCapacity.Value - c.TotalBooked.Value);
        if (c.WebCapacity is > 0 && c.WebBooked is not null)
            spots = Math.Min(spots ?? int.MaxValue, Math.Max(0, c.WebCapacity.Value - c.WebBooked.Value));
        var trainer = c.Staff?.DisplayName ?? c.Staff?.Name;   // the name only: never contact details
        return new StudioClassDto(c.Id!.Value, c.ClassDescription?.Name, start, end, c.Location?.Id, c.Location?.Name,
            trainer, spots);
    }

    private static DateOnly? ParseDay(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            return d;
        throw StudioException.BadRequest($"'{name}' must be a date written yyyy-MM-dd.");
    }

    public static DateOnly ParseRequiredDay(string? value, string name) =>
        ParseDay(value, name) ?? throw StudioException.BadRequest($"'{name}' is required (yyyy-MM-dd).");

    // ---- feature 2: session times ---------------------------------------------------------------------------------

    public async Task<StudioSlotListDto> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (to < from)
            throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber + 1 > MaxSlotRangeDays)
            throw StudioException.BadRequest($"Ask for at most {MaxSlotRangeDays} days at a time.");

        var sessionType = await RequireAppointmentTypeAsync(sessionTypeId, ct);
        var zone = await _site.GetZoneAsync(ct);
        var times = await GetStartTimesAsync(sessionTypeId, ct);
        var length = TimeSpan.FromMinutes(LengthMinutes(sessionType));

        var slots = new List<StudioSlotDto>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var time in times)
            {
                var local = day.ToDateTime(time);
                if (zone.IsInvalidTime(local))
                    continue;   // this wall-clock time does not exist on a clock-change day
                var offsets = zone.IsAmbiguousTime(local)
                    ? zone.GetAmbiguousTimeOffsets(local).OrderByDescending(o => o).ToArray()
                    : new[] { zone.GetUtcOffset(local) };
                foreach (var offset in offsets)
                {
                    var start = new DateTimeOffset(local, offset);
                    slots.Add(new StudioSlotDto(start, start + length));
                }
            }
        }
        return new StudioSlotListDto(sessionTypeId, sessionType.Name, slots);
    }

    public async Task<SessionType> RequireAppointmentTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var types = await _site.GetSessionTypesAsync(ct);
        var type = types.FirstOrDefault(t => t.Id == sessionTypeId);
        if (type is null || type.Type is null || !type.Type.Is("Appointment"))
            throw StudioException.NotFound("That is not a session type the studio offers for one-to-one sessions.");
        return type;
    }

    public static int LengthMinutes(SessionType type) => type.DefaultTimeLength ?? type.StaffTimeLength ?? 60;

    /// <summary>The times of day a session of this type can start on any day (the studio's start grid).</summary>
    public async Task<IReadOnlyList<TimeOnly>> GetStartTimesAsync(int sessionTypeId, CancellationToken ct)
    {
        var response = await _gw.ReadAsync((token, options, c) => _gw.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestSessionTypeIds = new[] { sessionTypeId },
            }, options, c), ct);

        // The per-type group holds the whole set; the top-level list is paged, so it is not read.
        var group = response.SessionTypeActiveSessionTimes?.FirstOrDefault(g => g.SessionTypeId == sessionTypeId);
        var raw = group?.ActiveSessionTimes ?? new List<string>();
        var result = new List<TimeOnly>();
        foreach (var text in raw)
        {
            if (!TimeOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
                throw StudioException.Unavailable("The studio sent session times in a form the app does not understand.");
            result.Add(t);
        }
        return result.Distinct().OrderBy(t => t).ToList();
    }
}
