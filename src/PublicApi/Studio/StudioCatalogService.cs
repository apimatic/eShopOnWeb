using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Read side: class timetable, session start times, trainers, and the lookups bookings validate against.</summary>
public partial class StudioCatalogService
{
    public const int MaxRangeDays = 31;
    private const int LookupDays = 365;

    private readonly MindbodyGateway _gateway;
    private readonly StudioSiteContext _site;
    private readonly TimeProvider _time;

    public StudioCatalogService(MindbodyGateway gateway, StudioSiteContext site, TimeProvider time)
    {
        _gateway = gateway;
        _site = site;
        _time = time;
    }

    public async Task<IReadOnlyList<StudioClassDto>> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken requestAborted)
    {
        using var budget = MindbodyGateway.Budget(requestAborted);
        var ct = budget.Token;
        var tz = await _site.TimeZoneAsync(ct);

        var start = from ?? StudioTime.Today(tz, _time);
        var end = to ?? start.AddDays(7);
        ValidateRange(start, end);

        var classes = await ReadClassesAsync(tz, start, end, null, shopperView: true, ct);
        return classes
            .Where(c => c.Class.Active != false && c.Class.IsCanceled != true)
            .Where(c => c.Start is not null && c.End is not null)
            .Select(c => ToDto(c))
            .Where(d => DateOnly.FromDateTime(d.StartTime.DateTime) >= start && DateOnly.FromDateTime(d.StartTime.DateTime) <= end)
            .OrderBy(d => d.StartTime)
            .ToList();
    }

    public async Task<IReadOnlyList<StudioSlotDto>> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken requestAborted)
    {
        using var budget = MindbodyGateway.Budget(requestAborted);
        var ct = budget.Token;
        ValidateRange(from, to);

        var sessionType = (await _site.SessionTypesAsync(ct)).FirstOrDefault(s => s.Id == sessionTypeId)
            ?? throw new StudioException(HttpStatusCode.NotFound, $"Session type {sessionTypeId} is not offered.");
        var tz = await _site.TimeZoneAsync(ct);
        var grid = await ReadGridAsync(sessionTypeId, ct);
        var length = TimeSpan.FromMinutes(sessionType.DefaultTimeLength ?? sessionType.StaffTimeLength ?? 60);

        var slots = new List<StudioSlotDto>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var tod in grid)
            {
                var wall = day.ToDateTime(TimeOnly.FromTimeSpan(tod));
                if (tz.IsInvalidTime(wall)) continue;
                var startTime = StudioTime.FromLocal(wall, tz);
                slots.Add(new StudioSlotDto(startTime, startTime + length));
            }
        }

        return slots;
    }

    public async Task<IReadOnlyList<StudioTrainerDto>> ListTrainersAsync(CancellationToken requestAborted)
    {
        using var budget = MindbodyGateway.Budget(requestAborted);
        var staff = await _gateway.ReadAllAsync(
            (c, offset, limit, t) => _gateway.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                RequestIncludeInactive = true, RequestLimit = limit, RequestOffset = offset,
                SiteId = _gateway.SiteId, Authorization = c.Token,
            }, c.Options, t),
            p => p.StaffMembers, p => p.PaginationResponse?.TotalResults, budget.Token);

        return staff.Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.Name, s.DisplayName, s.Email,
            s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio,
            s.ImageUrl, s.Active, s.ClassTeacher, s.AppointmentInstructor)).ToList();
    }

    public sealed record ClassRow(Class Class, DateTimeOffset? Start, DateTimeOffset? End);

    /// <summary>Reads every class in the window (all pages), with times normalised to the studio's zone.</summary>
    public async Task<List<ClassRow>> ReadClassesAsync(TimeZoneInfo tz, DateOnly from, DateOnly to, int? classId, bool shopperView, CancellationToken ct)
    {
        var lackedOffset = false;
        var all = await _gateway.ReadAllAsync(
            (c, offset, limit, t) => _gateway.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                RequestStartDateTime = new DateTimeOffset(from.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                RequestEndDateTime = new DateTimeOffset(to.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                RequestClassIds = classId is int id ? [id] : null,
                RequestHideCanceledClasses = shopperView ? true : null,
                RequestSchedulingWindow = shopperView ? true : null,
                RequestLimit = limit, RequestOffset = offset,
                SiteId = _gateway.SiteId, Authorization = c.Token,
            }, c.Options, t),
            p => p.Classes, p => p.PaginationResponse?.TotalResults, ct,
            c => lackedOffset |= c.WireTimesLackOffset);

        return all.Select(c => new ClassRow(c,
            c.StartDateTime is { } s ? StudioTime.ToSite(s, lackedOffset, tz) : null,
            c.EndDateTime is { } e ? StudioTime.ToSite(e, lackedOffset, tz) : null)).ToList();
    }

    /// <summary>Finds one class by id anywhere in the timetable ahead of today.</summary>
    public async Task<ClassRow?> FindClassAsync(int classId, bool shopperView, CancellationToken ct)
    {
        var tz = await _site.TimeZoneAsync(ct);
        var today = StudioTime.Today(tz, _time);
        var rows = await ReadClassesAsync(tz, today, today.AddDays(LookupDays), classId, shopperView, ct);
        return rows.FirstOrDefault(r => r.Class.Id == classId);
    }

    /// <summary>The times of day a session of this type can start (the studio's start grid, whether or not a trainer is free).</summary>
    public async Task<IReadOnlyList<TimeSpan>> ReadGridAsync(int sessionTypeId, CancellationToken ct)
    {
        var response = await _gateway.ReadAsync((c, t) => _gateway.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                RequestSessionTypeIds = [sessionTypeId], SiteId = _gateway.SiteId, Authorization = c.Token,
            }, c.Options, t), ct);

        // The per-type list is not paged and is complete; the flat list is paged and is only a fallback when it is absent.
        IReadOnlyList<string>? raw = response.SessionTypeActiveSessionTimes?
            .FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes;
        if (raw is null)
        {
            var all = new List<string>(response.ActiveSessionTimes ?? []);
            var total = response.PaginationResponse?.TotalResults;
            if (total is int n && all.Count < n)
                throw new StudioException((HttpStatusCode)422, "The studio's session times could not be read in full; try again.");
            raw = all;
        }

        return raw.Select(TimeOfDay).Where(t => t is not null).Select(t => t!.Value).Distinct().Order().ToList();
    }

    /// <summary>Layout of a start-time string is not fixed: take the wall-clock time out of it without converting any zone.</summary>
    private static TimeSpan? TimeOfDay(string s)
    {
        var m = ClockRegex().Match(s ?? "");
        if (!m.Success) return null;
        var hour = int.Parse(m.Groups["h"].Value, CultureInfo.InvariantCulture);
        var minute = int.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture);
        var meridiem = m.Groups["ap"].Value.ToUpperInvariant();
        if (meridiem == "PM" && hour < 12) hour += 12;
        if (meridiem == "AM" && hour == 12) hour = 0;
        return hour is >= 0 and < 24 && minute is >= 0 and < 60 ? new TimeSpan(hour, minute, 0) : null;
    }

    private static StudioClassDto ToDto(ClassRow c) => new(
        c.Class.Id ?? 0,
        c.Class.ClassDescription?.Name,
        c.Class.ClassDescription?.Description,
        c.Start!.Value,
        c.End!.Value,
        c.Class.Location?.Id,
        c.Class.Location?.Name,
        c.Class.Staff is { } s ? s.DisplayName ?? s.Name ?? $"{s.FirstName} {s.LastName}".Trim() : null,
        c.Class.MaxCapacity,
        c.Class.TotalBooked,
        c.Class.MaxCapacity is int max ? Math.Max(0, max - (c.Class.TotalBooked ?? 0)) : null,
        c.Class.IsWaitlistAvailable);

    private static void ValidateRange(DateOnly from, DateOnly to)
    {
        if (to < from) throw new StudioException(HttpStatusCode.BadRequest, "'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber > MaxRangeDays)
            throw new StudioException(HttpStatusCode.BadRequest, $"A range can cover at most {MaxRangeDays} days.");
    }

    [GeneratedRegex(@"(?<!\d)(?<h>\d{1,2}):(?<m>\d{2})(?::\d{2}(?:\.\d+)?)?\s*(?<ap>AM|PM)?", RegexOptions.IgnoreCase)]
    private static partial Regex ClockRegex();
}
