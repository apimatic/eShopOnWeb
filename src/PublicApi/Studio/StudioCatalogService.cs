using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public record StudioClassDto(int Id, string? Name, string StartTime, string EndTime, int? LocationId,
    string? LocationName, string? Trainer, bool? IsWaitlistAvailable);

public record StudioClassListDto(IReadOnlyList<StudioClassDto> Classes, bool Truncated, int? TotalResults);

public record StudioSlotDto(string StartTime, string EndTime);

public record StudioSlotListDto(int SessionTypeId, IReadOnlyList<StudioSlotDto> Slots, bool Truncated, string? NextFrom);

public record StudioTrainerDto(long? Id, string? FirstName, string? LastName, string? DisplayName, string? Email,
    string? MobilePhone, string? HomePhone, string? WorkPhone, string? Address, string? City, string? State,
    string? PostalCode, string? Country, string? Bio, string? ImageUrl, bool? Active, bool? AppointmentInstructor,
    bool? ClassTeacher);

public record StudioTrainerListDto(IReadOnlyList<StudioTrainerDto> Trainers, bool Truncated, int? TotalResults,
    bool ContactDetailsLimited);

/// <summary>Reads from the studio's schedule: classes, session times and trainers.</summary>
public sealed class StudioCatalogService
{
    public const int MaxClassDays = 62;
    public const int MaxSlotItems = 50_000;

    private readonly StudioGateway _gw;
    private readonly TimeProvider _time;

    public StudioCatalogService(StudioGateway gateway, TimeProvider? time = null)
    {
        _gw = gateway;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// The SDK sends instants as UTC and Mindbody reads only the calendar date. Noon UTC is the same calendar date
    /// in every site zone from UTC-11 to UTC+11, so the date that reaches Mindbody is the one asked for.
    /// </summary>
    private static DateTimeOffset DateAsNoonUtc(DateOnly d) => new(d.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);

    public static bool IsAttendable(Class c, DateTimeOffset now) =>
        c.IsCanceled != true && c.Active != false && c.Id is not null && c.StartDateTime is not null &&
        !(c.IsAvailable == false && c.IsWaitlistAvailable != true);

    public async Task<StudioClassListDto> Classes(string? from, string? to, CancellationToken ct)
    {
        var zone = await _gw.SiteTimeZone(ct);
        var today = SiteTime.Today(zone, _time);
        var start = today;
        if (from is not null && !SiteTime.TryParseDate(from, zone, out start))
            throw StudioException.BadRequest("'from' must be a date (yyyy-MM-dd) or an ISO-8601 date-time.");
        var end = start.AddDays(7);
        if (to is not null && !SiteTime.TryParseDate(to, zone, out end))
            throw StudioException.BadRequest("'to' must be a date (yyyy-MM-dd) or an ISO-8601 date-time.");
        if (from is not null && to is null) end = start.AddDays(7);
        if (end < start) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber > MaxClassDays)
            throw StudioException.BadRequest($"The range may cover at most {MaxClassDays} days.");

        // Mindbody compares the calendar date only, so send the site-local dates and filter by instant here.
        var windowStart = SiteTime.FromLocal(start.ToDateTime(TimeOnly.MinValue), zone);
        var windowEnd = SiteTime.FromLocal(end.AddDays(1).ToDateTime(TimeOnly.MinValue), zone);
        var now = _time.GetUtcNow();

        var (items, truncated, total) = await _gw.Page<Class>(async (offset, limit) =>
        {
            var r = await _gw.Read((auth, ro, c) => _gw.Client.ClassApi.GetClasses(new MindbodyPublicApi.Requests.ClassApi.GetClassesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = auth,
                RequestStartDateTime = DateAsNoonUtc(start),
                RequestEndDateTime = DateAsNoonUtc(end),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, ro, c), ct);
            return (r.Classes, r.PaginationResponse);
        });

        var list = new List<(DateTimeOffset Start, StudioClassDto Dto)>();
        foreach (var c in items)
        {
            if (!IsAttendable(c, now)) continue;
            var s = SiteTime.FromProvider(c.StartDateTime!.Value, zone);
            var e = c.EndDateTime is { } ed ? SiteTime.FromProvider(ed, zone) : s;
            if (s < windowStart || s >= windowEnd) continue;
            if (e <= now) continue; // already over: not something a shopper can attend
            list.Add((s, new StudioClassDto(c.Id!.Value, c.ClassDescription?.Name, SiteTime.Iso(s), SiteTime.Iso(e),
                c.Location?.Id, c.Location?.Name, c.Staff?.Name ?? c.Staff?.DisplayName, c.IsWaitlistAvailable)));
        }
        return new StudioClassListDto(list.OrderBy(x => x.Start).Select(x => x.Dto).ToList(), truncated, total);
    }

    public async Task<StudioSlotListDto> Slots(int? sessionTypeId, string? from, string? to, CancellationToken ct)
    {
        if (sessionTypeId is null) throw StudioException.BadRequest("'sessionTypeId' is required.");
        var zone = await _gw.SiteTimeZone(ct);
        if (!SiteTime.TryParseDate(from, zone, out var start))
            throw StudioException.BadRequest("'from' is required: a date (yyyy-MM-dd) or an ISO-8601 date-time.");
        if (!SiteTime.TryParseDate(to, zone, out var end))
            throw StudioException.BadRequest("'to' is required: a date (yyyy-MM-dd) or an ISO-8601 date-time.");
        if (end < start) throw StudioException.BadRequest("'to' must not be before 'from'.");

        var type = (await _gw.SessionTypes(ct)).FirstOrDefault(t => t.Id == sessionTypeId);
        if (type is null)
            throw StudioException.NotFound($"Session type {sessionTypeId} is not offered by the studio.");
        var minutes = type.DefaultTimeLength is > 0 ? type.DefaultTimeLength.Value : 60;

        var res = await _gw.Read((auth, ro, c) => _gw.Client.AppointmentApi.GetActiveSessionTimes(
            new MindbodyPublicApi.Requests.AppointmentApi.GetActiveSessionTimesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = auth,
                RequestSessionTypeIds = new[] { sessionTypeId.Value },
            }, ro, c), ct);

        var grid = (res.SessionTypeActiveSessionTimes?.Where(s => s.SessionTypeId == sessionTypeId).SelectMany(s => s.ActiveSessionTimes ?? Array.Empty<string>())
                    ?? Enumerable.Empty<string>())
            .Select(ParseTimeOfDay).Where(t => t is not null).Select(t => t!.Value).Distinct().OrderBy(t => t).ToList();

        var slots = new List<StudioSlotDto>();
        for (var day = start; day <= end; day = day.AddDays(1))
        {
            foreach (var t in grid)
            {
                var wall = day.ToDateTime(t);
                var zoneWall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
                if (zone.IsInvalidTime(zoneWall)) continue; // does not exist on that day (clocks go forward)
                var offsets = zone.IsAmbiguousTime(zoneWall)
                    ? zone.GetAmbiguousTimeOffsets(zoneWall).OrderByDescending(o => o).ToArray()
                    : new[] { zone.GetUtcOffset(zoneWall) };
                foreach (var off in offsets)
                {
                    if (slots.Count >= MaxSlotItems)
                        return new StudioSlotListDto(sessionTypeId.Value, slots, true, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                    var s = new DateTimeOffset(zoneWall, off);
                    var e = SiteTime.InSite(s.AddMinutes(minutes), zone);
                    slots.Add(new StudioSlotDto(SiteTime.Iso(s), SiteTime.Iso(e)));
                }
            }
        }
        return new StudioSlotListDto(sessionTypeId.Value, slots, false, null);
    }

    public static TimeOnly? ParseTimeOfDay(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        raw = raw.Trim();
        if (TimeOnly.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) return t;
        if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)) return TimeOnly.FromDateTime(dt);
        return null;
    }

    public async Task<StudioTrainerListDto> Trainers(CancellationToken ct)
    {
        var (items, truncated, total) = await _gw.Page<Staff>(async (offset, limit) =>
        {
            var r = await _gw.Read((auth, ro, c) => _gw.Client.StaffApi.GetStaff(new MindbodyPublicApi.Requests.StaffApi.GetStaffOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = auth,
                RequestIncludeInactive = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, ro, c), ct);
            return (r.StaffMembers, r.PaginationResponse);
        });
        var trainers = items
            .Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName ?? s.Name, s.Email, s.MobilePhone,
                s.HomePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio, s.ImageUrl, s.Active,
                s.AppointmentInstructor, s.ClassTeacher))
            .ToList();
        var limited = trainers.Count > 0 && trainers.All(t => string.IsNullOrEmpty(t.Email) && string.IsNullOrEmpty(t.MobilePhone) &&
                                                              string.IsNullOrEmpty(t.HomePhone) && string.IsNullOrEmpty(t.WorkPhone) &&
                                                              string.IsNullOrEmpty(t.Address));
        return new StudioTrainerListDto(trainers, truncated, total, limited);
    }
}
