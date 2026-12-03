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

public record StudioClassDto(int ClassId, string? Name, DateTimeOffset StartTime, DateTimeOffset EndTime,
    int? LocationId, string? LocationName, string? Instructor, int? SpotsLeft);

public record StudioClassList(DateOnly From, DateOnly To, IReadOnlyList<StudioClassDto> Classes, bool IsComplete);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotList(int SessionTypeId, DateOnly From, DateOnly To, IReadOnlyList<StudioSlotDto> Slots, bool IsComplete);

public record StudioTrainerList(IReadOnlyList<Staff> Trainers, bool IsComplete);

public class StudioCatalogService
{
    public const int MaxSlotRangeDays = 92;
    private readonly StudioGateway _gw;

    public StudioCatalogService(StudioGateway gw) => _gw = gw;

    /// <summary>The one rule for "a class a shopper can attend"; listing and booking both use it.</summary>
    public static bool IsAttendable(Class c, DateTimeOffset startLocal, DateTimeOffset endLocal, DateTimeOffset nowSite)
    {
        if (c.IsCanceled == true || c.Active == false || c.IsAvailable == false) return false;
        if (endLocal <= nowSite) return false;
        if (c.MaxCapacity is int max && c.TotalBooked is int booked && booked >= max) return false;
        return true;
    }

    public static StudioClassDto ToDto(Class c, TimeZoneInfo site)
    {
        var start = SiteTime.FromWire(c.StartDateTime!.Value, site);
        var end = SiteTime.FromWire(c.EndDateTime ?? c.StartDateTime.Value.AddHours(1), site);
        int? left = c.MaxCapacity is int m && c.TotalBooked is int b ? Math.Max(0, m - b) : null;
        return new StudioClassDto(c.Id!.Value, c.ClassDescription?.Name, start, end, c.Location?.Id, c.Location?.Name,
            c.Staff?.DisplayName ?? c.Staff?.Name, left);
    }

    // ---- 1. classes ----

    public async Task<StudioClassList> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var site = await _gw.GetTimeZoneAsync(ct);
        var today = SiteTime.Today(site);
        var f = from ?? today;
        var t = to ?? (from is null ? today.AddDays(7) : f.AddDays(7));
        if (t < f) throw new StudioException(400, "'to' must not be before 'from'.");
        if (t.DayNumber - f.DayNumber > 92) throw new StudioException(400, "The range may span at most 92 days.");

        var nowSite = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, site);
        var (classes, complete) = await ReadClassesAsync(f, t, null, hideCanceled: true, schedulingWindow: true, ct);
        var list = new List<StudioClassDto>();
        foreach (var c in classes)
        {
            if (c.Id is null || c.StartDateTime is null) { complete = false; continue; }
            var start = SiteTime.FromWire(c.StartDateTime.Value, site);
            var end = SiteTime.FromWire(c.EndDateTime ?? c.StartDateTime.Value.AddHours(1), site);
            var day = DateOnly.FromDateTime(start.DateTime);
            if (day < f || day > t) continue;
            if (!IsAttendable(c, start, end, nowSite)) continue;
            list.Add(ToDto(c, site));
        }
        return new StudioClassList(f, t, list.OrderBy(c => c.StartTime).ToList(), complete);
    }

    /// <summary>Reads GetClasses to the end; false means the read stopped at the page cap.</summary>
    public async Task<(List<Class> Classes, bool Complete)> ReadClassesAsync(DateOnly from, DateOnly to,
        IReadOnlyList<int>? classIds, bool hideCanceled, bool schedulingWindow, CancellationToken ct)
    {
        var all = new List<Class>();
        var site = await _gw.GetTimeZoneAsync(ct);
        for (int page = 0, offset = 0; page < StudioGateway.MaxPages; page++, offset += StudioGateway.PageSize)
        {
            var r = await _gw.RunAsync(token => _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestStartDateTime = SiteTime.DateFilter(from, site),
                RequestEndDateTime = SiteTime.DateFilter(to, site),
                RequestClassIds = classIds,
                RequestHideCanceledClasses = hideCanceled ? true : null,
                RequestSchedulingWindow = schedulingWindow ? true : null,
                RequestLimit = StudioGateway.PageSize,
                RequestOffset = offset
            }, cancellationToken: ct), ct);
            var got = r.Classes ?? [];
            all.AddRange(got);
            var total = r.PaginationResponse?.TotalResults;
            if (got.Count == 0 || (total is not null && offset + StudioGateway.PageSize >= total)) return (all, true);
            if (total is null && got.Count < StudioGateway.PageSize) return (all, true);
        }
        return (all, false);
    }

    // ---- 2. session times ----

    public async Task<StudioSlotList> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (to < from) throw new StudioException(400, "'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber + 1 > MaxSlotRangeDays)
            throw new StudioException(400, $"The range may span at most {MaxSlotRangeDays} days.");

        var types = await _gw.GetSessionTypesAsync(ct);
        var type = types.FirstOrDefault(s => s.Id == sessionTypeId);
        if (type is null) throw new StudioException(404, $"The studio has no session type {sessionTypeId}.");
        var site = await _gw.GetTimeZoneAsync(ct);
        var minutes = type.DefaultTimeLength is > 0 ? type.DefaultTimeLength!.Value : 60;

        // The operation takes no dates: it returns the times of day a session can start; the days are ours.
        var r = await _gw.RunAsync(token => _gw.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = token,
            RequestSessionTypeIds = [sessionTypeId]
        }, cancellationToken: ct), ct);
        var strings = r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes ?? [];

        bool complete = true;
        var times = new List<TimeOnly>();
        foreach (var s in strings)
        {
            if (TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var tod)) times.Add(tod);
            else complete = false;
        }
        times = times.Distinct().OrderBy(x => x).ToList();

        var nowSite = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, site);
        var slots = new List<StudioSlotDto>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var tod in times)
            {
                var start = SiteTime.FromLocal(day.ToDateTime(tod), site);
                if (start <= nowSite) continue;
                var end = SiteTime.FromLocal(start.DateTime.AddMinutes(minutes), site);
                slots.Add(new StudioSlotDto(start, end));
            }
        }
        return new StudioSlotList(sessionTypeId, from, to, slots, complete);
    }

    // ---- 5. trainers ----

    public async Task<StudioTrainerList> ListTrainersAsync(CancellationToken ct)
    {
        var all = new List<Staff>();
        bool complete = false;
        for (int page = 0, offset = 0; page < StudioGateway.MaxPages; page++, offset += StudioGateway.PageSize)
        {
            var r = await _gw.RunAsync(token => _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestLimit = StudioGateway.PageSize,
                RequestOffset = offset
            }, cancellationToken: ct), ct);
            var got = r.StaffMembers ?? [];
            all.AddRange(got);
            var total = r.PaginationResponse?.TotalResults;
            if (got.Count == 0 || (total is not null ? offset + StudioGateway.PageSize >= total : got.Count < StudioGateway.PageSize))
            { complete = true; break; }
        }

        // Without the staff-viewing permission the studio answers with only the public fields: that is not "every trainer
        // with all contact details", so do not present it as such.
        if (all.Count > 0 && all.All(s => string.IsNullOrWhiteSpace(s.Email) && string.IsNullOrWhiteSpace(s.MobilePhone)
            && string.IsNullOrWhiteSpace(s.HomePhone) && string.IsNullOrWhiteSpace(s.WorkPhone) && string.IsNullOrWhiteSpace(s.Address)))
            throw new StudioException(502, "The studio account used by this app is not allowed to see trainers' contact details.");

        return new StudioTrainerList(all, complete);
    }
}
