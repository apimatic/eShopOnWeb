using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Read-side features: class list, session start times, trainers.</summary>
public sealed class StudioQueryService
{
    public const int MaxClassRangeDays = 31;
    public const int MaxSlotRangeDays = 366;
    private const int MaxSlots = 10_000;

    private readonly MindbodyGateway _mb;
    private readonly SiteFacts _facts;

    public StudioQueryService(MindbodyGateway mb, SiteFacts facts)
    {
        _mb = mb;
        _facts = facts;
    }

    public async Task<ClassListResponse> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var site = await _facts.GetAsync(ct);
        var nowWall = site.Time.NowWall(DateTimeOffset.UtcNow);
        var start = from ?? DateOnly.FromDateTime(nowWall);
        var end = to ?? start.AddDays(7);   // today and the following 7 days
        ValidateRange(start, end, MaxClassRangeDays);

        var classes = new List<Class>();
        var truncated = false;
        for (var page = 0; ; page++)
        {
            if (page >= SiteFacts.MaxPages) { truncated = true; break; }
            var offset = classes.Count;
            var r = await _mb.ReadAsync("GetClasses", (token, ro) => _mb.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestStartDateTime = StudioTime.ToWire(start.ToDateTime(TimeOnly.MinValue)),
                RequestEndDateTime = StudioTime.ToWire(end.AddDays(1).ToDateTime(TimeOnly.MinValue)),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = SiteFacts.PageSize,
                RequestOffset = offset,
            }, ro, ct), ct);
            var items = r.Classes ?? [];
            classes.AddRange(items);
            if (items.Count == 0) break;
            if (r.PaginationResponse?.TotalResults is int total ? classes.Count >= total : items.Count < SiteFacts.PageSize) break;
        }

        var result = classes
            .Where(c => StudioRules.IsOfferedToShoppers(c, nowWall))
            .Select(c => (Class: c, Day: DateOnly.FromDateTime(StudioTime.Wall(c.StartDateTime!.Value))))
            .Where(x => x.Day >= start && x.Day <= end)
            .Select(x => ToDto(site.Time, x.Class))
            .Where(x => x is not null)
            .Select(x => x!)
            .OrderBy(x => x.StartTime)
            .ToList();

        return new ClassListResponse(start, end, result, truncated);
    }

    internal static StudioClassDto? ToDto(StudioTime time, Class c)
    {
        var start = time.Anchor(StudioTime.Wall(c.StartDateTime!.Value));
        var end = time.Anchor(StudioTime.Wall(c.EndDateTime!.Value));
        if (start is null || end is null) return null;
        var left = c.WebCapacity is int cap ? Math.Max(0, cap - (c.WebBooked ?? 0)) : (int?)null;
        return new StudioClassDto(c.Id!.Value, c.ClassDescription?.Name, start.Value, end.Value,
            c.Location?.Id, c.Staff?.Id, c.Staff?.Name, left);
    }

    public async Task<SlotListResponse> ListSlotsAsync(int? sessionTypeId, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var missing = new List<string>();
        if (sessionTypeId is null) missing.Add("sessionTypeId");
        if (from is null) missing.Add("from");
        if (to is null) missing.Add("to");
        if (missing.Count > 0)
            throw new StudioException(400, $"Missing required value(s): {string.Join(", ", missing)}.");
        ValidateRange(from!.Value, to!.Value, MaxSlotRangeDays);

        var (site, sessionType, timesOfDay) = await SessionTimesAsync(sessionTypeId!.Value, ct);
        var length = TimeSpan.FromMinutes(sessionType.DefaultTimeLength ?? 60);
        var slots = StudioRules.ExpandSlots(site.Time, from.Value, to.Value, timesOfDay, length)
            .Take(MaxSlots + 1).ToList();
        if (slots.Count > MaxSlots)
            throw new StudioException(400, $"That range holds too many session times; ask for a shorter range.");
        return new SlotListResponse(sessionTypeId.Value, from.Value, to.Value,
            slots.Select(s => new SlotDto(s.StartTime, s.EndTime)).ToList());
    }

    /// <summary>The session type (must be one the studio offers online) and its start times of day.</summary>
    internal async Task<(SiteSnapshot Site, SessionType Type, IReadOnlyList<TimeSpan> TimesOfDay)> SessionTimesAsync(
        int sessionTypeId, CancellationToken ct)
    {
        var site = await _facts.GetAsync(ct);
        var type = site.SessionTypes.FirstOrDefault(t => t.Id == sessionTypeId && t.Type?.Value == "Appointment")
                   ?? throw new StudioException(422, "That session type is not offered.");
        var r = await _mb.ReadAsync("GetActiveSessionTimes", (token, ro) => _mb.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId],
            }, ro, ct), ct);
        var raw = r.SessionTypeActiveSessionTimes?.FirstOrDefault(x => x.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                  ?? r.ActiveSessionTimes;
        return (site, type, StudioRules.ParseTimesOfDay(raw));
    }

    public async Task<TrainerListResponse> ListTrainersAsync(CancellationToken ct)
    {
        var staff = new List<Staff>();
        var truncated = false;
        for (var page = 0; ; page++)
        {
            if (page >= SiteFacts.MaxPages) { truncated = true; break; }
            var offset = staff.Count;
            var r = await _mb.ReadAsync("GetStaff", (token, ro) => _mb.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _mb.SiteId,
                Authorization = token,
                RequestLimit = SiteFacts.PageSize,
                RequestOffset = offset,
            }, ro, ct), ct);
            var items = r.StaffMembers ?? [];
            staff.AddRange(items);
            if (items.Count == 0) break;
            if (r.PaginationResponse?.TotalResults is int total ? staff.Count >= total : items.Count < SiteFacts.PageSize) break;
        }

        // Mindbody's own system accounts (negative ids, e.g. "Autoemail") are not trainers.
        return new TrainerListResponse(staff.Where(s => s.Id is > 0).Select(s => new TrainerDto(s.Id, s.FirstName, s.LastName,
            s.DisplayName ?? s.Name, s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State,
            s.PostalCode, s.Country, s.Bio, s.Active)).ToList(), truncated);
    }

    internal static void ValidateRange(DateOnly from, DateOnly to, int maxDays)
    {
        if (to < from)
            throw new StudioException(400, "'from' must not be after 'to'.");
        if (to.DayNumber - from.DayNumber + 1 > maxDays)
            throw new StudioException(400, $"The range may span at most {maxDays} days.");
    }

    /// <summary>The class with that id, or null (used to check a class before booking it).</summary>
    internal async Task<Class?> FindClassAsync(int classId, CancellationToken ct)
    {
        // Without a date range Mindbody looks at today only, so search the whole coming year.
        var site = await _facts.GetAsync(ct);
        var today = site.Time.NowWall(DateTimeOffset.UtcNow).Date;
        var r = await _mb.ReadAsync("GetClasses", (token, ro) => _mb.Client.ClassApi.GetClasses(new GetClassesOperationRequest
        {
            SiteId = _mb.SiteId,
            Authorization = token,
            RequestClassIds = [classId],
            RequestStartDateTime = StudioTime.ToWire(today.AddDays(-1)),
            RequestEndDateTime = StudioTime.ToWire(today.AddDays(366)),
            RequestSchedulingWindow = true,
        }, ro, ct), ct);
        return r.Classes?.FirstOrDefault(c => c.Id == classId);
    }
}
