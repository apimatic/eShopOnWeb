using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;
using StudioClass = MindbodyPublicApi.Models.Class;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public record StudioClassDto(int Id, string? Name, DateTimeOffset StartTime, DateTimeOffset EndTime, int? LocationId, string? LocationName, string? Trainer);
public record StudioClassList(IReadOnlyList<StudioClassDto> Classes, bool IsComplete, int? TotalResults, int? NextOffset);
public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);
public record StudioSlotList(int SessionTypeId, IReadOnlyList<StudioSlotDto> Slots);
public record StudioTrainerDto(long? Id, string? FirstName, string? LastName, string? DisplayName, string? Bio, string? ImageUrl, bool? Active,
    string? Email, string? HomePhone, string? MobilePhone, string? WorkPhone, string? Address, string? City, string? State, string? PostalCode, string? Country);
public record StudioTrainerList(IReadOnlyList<StudioTrainerDto> Trainers, bool IsComplete, int? TotalResults, int? NextOffset);

/// <summary>Result of walking a paged list by hand: what was read, and whether the walk reached the end.</summary>
public record PagedRead<T>(IReadOnlyList<T> Items, bool IsComplete, int? TotalResults, int? NextOffset);

/// <summary>The read-side features, and the look-ups that define the legal values the write side checks against.</summary>
public sealed class StudioReadService
{
    public const int PageSize = 100;
    public const int MaxPages = 20;

    private readonly MindbodyGateway _gateway;
    private readonly SiteClock _clock;
    private readonly TimeProvider _time;

    public StudioReadService(MindbodyGateway gateway, SiteClock clock, TimeProvider time)
    {
        _gateway = gateway;
        _clock = clock;
        _time = time;
    }

    /// <summary>Walks Limit/Offset pages up to the page cap. The result says whether it reached the end.</summary>
    public static async Task<PagedRead<T>> Walk<T>(Func<int, Task<(IReadOnlyList<T>? Items, int? Total)>> page, CancellationToken ct)
    {
        var all = new List<T>();
        var offset = 0;
        int? total = null;
        for (var i = 0; i < MaxPages; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (items, t) = await page(offset);
            total = t ?? total;
            var got = items?.Count ?? 0;
            if (items is not null) all.AddRange(items);
            offset += got;
            if (got == 0 || got < PageSize || (total is int tt && offset >= tt))
                return new PagedRead<T>(all, true, total, null);
        }
        return new PagedRead<T>(all, false, total, offset); // stopped at the cap: say so
    }

    // ---------------------------------------------------------------- classes

    /// <summary>A class a shopper can attend: not cancelled, active, open, still ahead of us and not full.</summary>
    public bool ShopperCanAttend(StudioClass c) =>
        c.Id.HasValue && c.StartDateTime.HasValue && c.EndDateTime.HasValue
        && c.IsCanceled != true && c.Active != false && c.IsAvailable != false
        && c.StartDateTime.Value > _time.GetUtcNow()
        && (c.WebCapacity is not int cap || c.WebBooked is not int booked || booked < cap);

    /// <summary>A date for a query: the studio reads the instant in its own zone, so noon UTC lands on the intended calendar day for any zone.</summary>
    private static DateTimeOffset DayStart(DateOnly d) => new(d.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);

    public Task<PagedRead<StudioClass>> ReadClasses(DateOnly from, DateOnly to, IReadOnlyList<int>? ids, CancellationToken ct) =>
        Walk<StudioClass>(async offset =>
        {
            var r = await _gateway.Read(c => c.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Authorization,
                RequestStartDateTime = DayStart(from),
                RequestEndDateTime = DayStart(to),
                RequestClassIds = ids,
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, c.Options, c.Ct), ct);
            var items = r.Classes;
            _clock.Learn((items ?? []).Where(x => x.StartDateTime.HasValue).Select(x => x.StartDateTime!.Value));
            return (items, r.PaginationResponse?.TotalResults);
        }, ct);

    public async Task<StudioClassList> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var start = from ?? _clock.Today();
        var end = to ?? start.AddDays(7);
        if (end < start) throw new StudioException(400, "'to' must not be before 'from'.");
        if (end.DayNumber - start.DayNumber > 92) throw new StudioException(400, "The range may cover at most 92 days.");

        var read = await ReadClasses(start, end, null, ct);
        var list = read.Items.Where(ShopperCanAttend)
            .OrderBy(c => c.StartDateTime)
            .Select(c => new StudioClassDto(c.Id!.Value, c.ClassDescription?.Name, c.StartDateTime!.Value, c.EndDateTime!.Value,
                c.Location?.Id, c.Location?.Name, c.Staff?.DisplayName ?? c.Staff?.Name))
            .ToList();
        return new StudioClassList(list, read.IsComplete, read.TotalResults, read.NextOffset);
    }

    /// <summary>The timetable window searched for a class id: from yesterday to a year ahead.</summary>
    public (DateOnly From, DateOnly To) TimetableWindow()
    {
        var today = _clock.Today();
        return (today.AddDays(-1), today.AddDays(366));
    }

    /// <summary>Finds one class of the timetable by id and checks it against the predicate (the shopper list's, or the operator's looser one).</summary>
    public async Task<StudioClass> FindClassAsync(int classId, bool forShopper, CancellationToken ct)
    {
        var (from, to) = TimetableWindow();
        var read = await Walk<StudioClass>(async offset =>
        {
            var r = await _gateway.Read(c => c.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Authorization,
                RequestClassIds = [classId],
                RequestStartDateTime = DayStart(from),
                RequestEndDateTime = DayStart(to),
                RequestHideCanceledClasses = forShopper ? true : null,
                RequestSchedulingWindow = forShopper ? true : null,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, c.Options, c.Ct), ct);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        }, ct);

        var found = read.Items.FirstOrDefault(x => x.Id == classId);
        if (found is null)
        {
            if (!read.IsComplete) throw new StudioException(503, "The class could not be verified; try again.");
            throw new StudioException(404, "There is no such class in the timetable.");
        }
        if (found.IsCanceled == true)
            throw new StudioException(409, "That class has been cancelled.");
        if (forShopper && !ShopperCanAttend(found))
            throw new StudioException(409, "That class is not open for booking.");
        return found;
    }

    // ---------------------------------------------------------------- session types and slots

    public Task<PagedRead<SessionType>> ReadSessionTypes(CancellationToken ct) =>
        Walk<SessionType>(async offset =>
        {
            var r = await _gateway.Read(c => c.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Authorization,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, c.Options, c.Ct), ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, ct);

    /// <summary>The session type must be a one-to-one session type the studio offers; fails closed when the list was cut short.</summary>
    public async Task<SessionType> EnsureOfferedSessionType(int sessionTypeId, CancellationToken ct)
    {
        var read = await ReadSessionTypes(ct);
        var type = read.Items.FirstOrDefault(t => t.Id == sessionTypeId);
        if (type is null)
        {
            if (!read.IsComplete) throw new StudioException(503, "The session types could not be verified; try again.");
            throw new StudioException(404, "There is no such session type.");
        }
        if (type.Type != Type1.Appointment)
            throw new StudioException(400, "That session type is not a one-to-one session.");
        return type;
    }

    /// <summary>The wall-clock times a session of this type can start in a day (the grid), whether or not a trainer is free.</summary>
    public async Task<List<TimeOnly>> GridAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await _gateway.Read(c => c.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = c.SiteId,
            Authorization = c.Authorization,
            RequestSessionTypeIds = [sessionTypeId],
        }, c.Options, c.Ct), ct);

        var raw = r.SessionTypeActiveSessionTimes?.FirstOrDefault(x => x.SessionTypeId == sessionTypeId)?.ActiveSessionTimes ?? [];
        var times = new List<TimeOnly>();
        foreach (var s in raw)
        {
            if (!TimeOnly.TryParse(s, CultureInfo.InvariantCulture, out var t))
                throw new StudioException(502, "The studio returned a session time in an unsupported format.");
            times.Add(t);
        }
        return times.Distinct().OrderBy(t => t).ToList();
    }

    public async Task<StudioSlotList> SlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (to < from) throw new StudioException(400, "'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber > 366) throw new StudioException(400, "The range may cover at most 366 days.");

        var type = await EnsureOfferedSessionType(sessionTypeId, ct);
        var length = type.DefaultTimeLength ?? throw new StudioException(409, "That session type has no set length.");
        var grid = await GridAsync(sessionTypeId, ct);
        var offsetOf = await _clock.OffsetsAsync(from, to, ct);

        var slots = new List<StudioSlotDto>();
        for (var d = from; d <= to; d = d.AddDays(1))
        {
            var offset = offsetOf(d);
            foreach (var t in grid)
            {
                var start = new DateTimeOffset(d.ToDateTime(t), offset);
                slots.Add(new StudioSlotDto(start, start.AddMinutes(length)));
            }
        }
        return new StudioSlotList(sessionTypeId, slots);
    }

    /// <summary>The trainer availability covering a start time, from the studio's own bookable list (never from the caller).</summary>
    public async Task<Availability> FindAvailabilityAsync(int sessionTypeId, DateTimeOffset start, long? staffId, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(start.DateTime);
        var offset = await _clock.OffsetAsync(day, ct);
        var wall = start.ToOffset(offset).DateTime; // site wall-clock of the requested instant
        var wallDay = DateOnly.FromDateTime(wall);

        var read = await Walk<Availability>(async o =>
        {
            var r = await _gateway.Read(c => c.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Authorization,
                RequestSessionTypeIds = [sessionTypeId],
                RequestStartDate = DayStart(wallDay),
                RequestEndDate = DayStart(wallDay),
                RequestStaffIds = staffId.HasValue ? [staffId.Value] : null,
                RequestLimit = PageSize,
                RequestOffset = o,
            }, c.Options, c.Ct), ct);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        }, ct);

        // Availability times are site wall-clock text; the SDK labels them with the host's offset, so read the wall clock only.
        var match = read.Items
            .Where(a => a.StartDateTime.HasValue && a.Staff?.Id != null && a.Location?.Id != null)
            .Where(a => a.StartDateTime!.Value.DateTime <= wall && wall <= (a.BookableEndDateTime ?? a.EndDateTime ?? a.StartDateTime).Value.DateTime)
            .OrderBy(a => a.Staff!.Id)
            .FirstOrDefault();
        if (match is null)
        {
            if (!read.IsComplete) throw new StudioException(503, "The bookable times could not be verified; try again.");
            throw new StudioException(409, "No trainer is free at that time.");
        }
        return match;
    }

    // ---------------------------------------------------------------- trainers

    public async Task<StudioTrainerList> TrainersAsync(CancellationToken ct)
    {
        var read = await Walk<Staff>(async offset =>
        {
            var r = await _gateway.Read(c => c.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Authorization,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, c.Options, c.Ct), ct);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        }, ct);

        var trainers = read.Items
            .Where(s => s.ClassTeacher == true || s.AppointmentInstructor == true)
            .OrderBy(s => s.Id)
            .Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName ?? s.Name, s.Bio, s.ImageUrl, s.Active,
                s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country))
            .ToList();
        return new StudioTrainerList(trainers, read.IsComplete, read.TotalResults, read.NextOffset);
    }
}
