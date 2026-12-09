using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public sealed record ClassDto(
    int ClassId, string? Name, string? Description, int? LocationId, string? LocationName, string? StaffName,
    DateTimeOffset StartTime, DateTimeOffset EndTime, int? SpotsLeft);

public sealed record SlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public sealed record TrainerDto(
    long? Id, string? FirstName, string? LastName, string? DisplayName, string? Name, string? Bio, string? ImageUrl,
    string? Email, string? HomePhone, string? MobilePhone, string? WorkPhone,
    string? Address, string? City, string? State, string? PostalCode, string? Country,
    bool? Active, bool? ClassTeacher, bool? AppointmentInstructor, bool? IsMale,
    DateTimeOffset? EmploymentStart, DateTimeOffset? EmploymentEnd);

/// <summary>The read side: classes, session times and trainers.</summary>
public sealed class StudioQueryService
{
    public const int MaxClassDays = 366;
    public const int MaxSlotDays = 3650;

    private readonly MindbodyGateway _gateway;
    private readonly StudioSite _site;

    public StudioQueryService(MindbodyGateway gateway, StudioSite site)
    {
        _gateway = gateway;
        _site = site;
    }

    /// <summary>The caller's range as site-local days; an absent range is today and the next 7 days.</summary>
    private async Task<(TimeZoneInfo Tz, DateOnly From, DateOnly To)> RangeAsync(string? from, string? to, bool defaults,
        int maxDays, CancellationToken ct)
    {
        var tz = await _site.TimeZoneAsync(ct);
        var today = _site.Today(tz);

        DateOnly f = today, t;
        if (!string.IsNullOrWhiteSpace(from) && !StudioSite.TryParseDay(from, tz, out f))
            throw new StudioException(400, "from is not a valid date.");
        if (string.IsNullOrWhiteSpace(from) && !defaults)
            throw new StudioException(400, "from is required.");

        if (string.IsNullOrWhiteSpace(to))
        {
            if (!defaults) throw new StudioException(400, "to is required.");
            t = f.AddDays(7);
        }
        else if (!StudioSite.TryParseDay(to, tz, out t))
            throw new StudioException(400, "to is not a valid date.");

        if (t < f)
            throw new StudioException(400, "to cannot be before from.");
        if (t.DayNumber - f.DayNumber + 1 > maxDays)
            throw new StudioException(400, $"The range cannot cover more than {maxDays} days.");
        return (tz, f, t);
    }

    // ------------------------------------------------------------------ classes

    public async Task<(IReadOnlyList<ClassDto> Classes, bool IsComplete)> ClassesAsync(string? from, string? to, CancellationToken ct)
    {
        var (tz, f, t) = await RangeAsync(from, to, defaults: true, MaxClassDays, ct);

        var (classes, complete) = await StudioSite.ReadPagesAsync<MindbodyPublicApi.Models.Class>(async offset =>
        {
            var r = await _gateway.ReadAsync(auth => _gateway.Client.ClassApi.GetClasses(
                new MindbodyPublicApi.Requests.ClassApi.GetClassesOperationRequest
                {
                    SiteId = _gateway.SiteId, Authorization = auth,
                    RequestStartDateTime = StudioSite.DayParam(f, tz),
                    RequestEndDateTime = StudioSite.DayParam(t, tz),
                    RequestHideCanceledClasses = true,
                    RequestSchedulingWindow = true,
                    RequestLimit = StudioSite.PageSize, RequestOffset = offset,
                }, cancellationToken: ct), ct);
            return (r.Classes, r.PaginationResponse);
        }, ct);

        var now = _site.UtcNow;
        var list = new List<ClassDto>();
        foreach (var c in classes)
        {
            if (c.StartDateTime == null || c.EndDateTime == null) continue;
            var start = StudioSite.FromProvider(c.StartDateTime.Value, tz);
            var end = StudioSite.FromProvider(c.EndDateTime.Value, tz);
            if (!StudioSite.IsOffered(c, end, now)) continue;
            // the range is whole site-local days; the provider only compares dates
            var day = DateOnly.FromDateTime(start.DateTime);
            if (day < f || day > t) continue;

            var spots = c.MaxCapacity != null && c.TotalBooked != null ? Math.Max(0, c.MaxCapacity.Value - c.TotalBooked.Value) : (int?)null;
            list.Add(new ClassDto(c.Id!.Value, c.ClassDescription?.Name, c.ClassDescription?.Description,
                c.Location?.Id, c.Location?.Name, c.Staff?.Name ?? c.Staff?.DisplayName, start, end, spots));
        }
        return (list.OrderBy(c => c.StartTime).ThenBy(c => c.ClassId).ToList(), complete);
    }

    // ------------------------------------------------------------------ session times

    public async Task<IReadOnlyList<SlotDto>> SlotsAsync(int sessionTypeId, string? from, string? to, CancellationToken ct)
    {
        var (tz, f, t) = await RangeAsync(from, to, defaults: false, MaxSlotDays, ct);

        var sessionType = (await _site.SessionTypesAsync(ct)).FirstOrDefault(s => s.Id == sessionTypeId)
            ?? throw new StudioException(404, "That session type is not offered.");
        var length = sessionType.DefaultTimeLength ?? sessionType.StaffTimeLength ?? 60;

        var booking = new StudioSessionTimes(_gateway);
        var starts = await booking.StartTimesAsync(sessionTypeId, ct);

        var slots = new List<SlotDto>();
        for (var day = f; day <= t; day = day.AddDays(1))
        {
            foreach (var time in starts)
            {
                var wall = day.ToDateTime(TimeOnly.MinValue) + time;
                if (tz.IsInvalidTime(wall)) continue; // skipped by a clock change
                var start = StudioSite.FromWall(wall, tz);
                slots.Add(new SlotDto(start, StudioSite.ToSite(start.AddMinutes(length), tz)));
            }
        }
        return slots;
    }

    // ------------------------------------------------------------------ trainers

    public async Task<(IReadOnlyList<TrainerDto> Trainers, bool IsComplete)> TrainersAsync(CancellationToken ct)
    {
        var tz = await _site.TimeZoneAsync(ct);
        var (staff, complete) = await StudioSite.ReadPagesAsync<MindbodyPublicApi.Models.Staff>(async offset =>
        {
            var r = await _gateway.ReadAsync(auth => _gateway.Client.StaffApi.GetStaff(
                new MindbodyPublicApi.Requests.StaffApi.GetStaffOperationRequest
                {
                    SiteId = _gateway.SiteId, Authorization = auth, RequestIncludeInactive = true,
                    RequestLimit = StudioSite.PageSize, RequestOffset = offset,
                }, cancellationToken: ct), ct);
            return (r.StaffMembers, r.PaginationResponse);
        }, ct);

        DateTimeOffset? Site(DateTimeOffset? v) => v == null ? null : StudioSite.FromProvider(v.Value, tz);
        var list = staff.Select(s => new TrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName, s.Name, s.Bio, s.ImageUrl,
            s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country,
            s.Active, s.ClassTeacher, s.AppointmentInstructor, s.IsMale, Site(s.EmploymentStart), Site(s.EmploymentEnd))).ToList();
        return (list, complete);
    }
}

/// <summary>Reads a session type's start times of day (shared by the slot list and the booking check).</summary>
public sealed class StudioSessionTimes
{
    private readonly MindbodyGateway _gateway;

    public StudioSessionTimes(MindbodyGateway gateway) => _gateway = gateway;

    public async Task<IReadOnlyList<TimeSpan>> StartTimesAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await _gateway.ReadAsync(auth => _gateway.Client.AppointmentApi.GetActiveSessionTimes(
            new MindbodyPublicApi.Requests.AppointmentApi.GetActiveSessionTimesOperationRequest
            {
                SiteId = _gateway.SiteId, Authorization = auth, RequestSessionTypeIds = [sessionTypeId],
            }, cancellationToken: ct), ct);

        // The per-session-type list is the full set (the top-level list is the paged one).
        var times = r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes;
        var result = new SortedSet<TimeSpan>();
        foreach (var text in times ?? [])
        {
            if (TimeSpan.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var t)
                && t >= TimeSpan.Zero && t < TimeSpan.FromDays(1))
                result.Add(t);
            else if (DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
                         System.Globalization.DateTimeStyles.None, out var dt))
                result.Add(dt.TimeOfDay);
        }
        return result.ToList();
    }
}
