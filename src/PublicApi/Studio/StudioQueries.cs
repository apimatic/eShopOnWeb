using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public record StudioClassDto(
    int Id, string? Name, string? Description, string? Trainer, int? LocationId, string? Location,
    DateTimeOffset StartTime, DateTimeOffset EndTime, int? SpotsLeft);

public record StudioClassListDto(IReadOnlyList<StudioClassDto> Classes, bool IsComplete);

public record StudioSlotDto(DateTimeOffset StartTime, DateTimeOffset EndTime);

public record StudioSlotListDto(int SessionTypeId, IReadOnlyList<StudioSlotDto> Slots);

public record StudioTrainerDto(
    long? Id, string? FirstName, string? LastName, string? DisplayName, string? Email, string? HomePhone, string? MobilePhone,
    string? WorkPhone, string? Address, string? City, string? State, string? PostalCode, string? Country,
    string? Bio, string? ImageUrl, bool? Active, bool? ClassTeacher, bool? AppointmentInstructor);

public record StudioTrainerListDto(IReadOnlyList<StudioTrainerDto> Trainers, bool IsComplete);

/// <summary>Read-side features: class list, session start times, trainers. Also the shared paged-read helpers.</summary>
public class StudioQueries
{
    public const int PageSize = 100;
    public const int MaxPages = 50;
    private const int MaxSlotDays = 3660;

    private readonly MindbodyGateway _gw;
    private readonly SiteTimeProvider _siteTime;

    public StudioQueries(MindbodyGateway gw, SiteTimeProvider siteTime)
    {
        _gw = gw;
        _siteTime = siteTime;
    }

    /// <summary>Walks Limit/Offset pages; <c>complete</c> is false when the page cap stopped the walk.</summary>
    public static async Task<(List<T> Items, bool Complete)> PageAll<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> fetch)
    {
        var all = new List<T>();
        for (var page = 0; page < MaxPages; page++)
        {
            var (items, total) = await fetch(page * PageSize, PageSize);
            var count = items?.Count ?? 0;
            if (items is not null) all.AddRange(items);
            if (count == 0 || count < PageSize || (total is not null && all.Count >= total)) return (all, true);
        }
        return (all, false);
    }

    // ---- classes -----------------------------------------------------------------------------------------------

    public async Task<StudioClassListDto> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var site = await _siteTime.GetAsync(ct);
        var fromDay = from ?? site.Today(_gw.UtcNow);
        var toDay = to ?? fromDay.AddDays(7);
        if (toDay < fromDay) throw new StudioException(400, "'to' must not be before 'from'.");
        if (toDay.DayNumber - fromDay.DayNumber > 366) throw new StudioException(400, "The range may not exceed 366 days.");

        var (classes, complete) = await FetchClassesAsync(site, fromDay, toDay, null, staff: false, ct);
        var now = _gw.UtcNow;
        var list = classes
            .Where(c => IsAttendable(c, now))
            .Where(c => c.StartDateTime is { } s && site.DayOf(s) >= fromDay && site.DayOf(s) <= toDay)
            .OrderBy(c => c.StartDateTime)
            .Select(ToDto)
            .ToList();
        return new StudioClassListDto(list, complete);
    }

    /// <summary>The classes shoppers can attend: not cancelled, shown to consumers, not started, not full.</summary>
    public static bool IsAttendable(Class c, DateTimeOffset now) =>
        c is { Id: not null, StartDateTime: not null, EndDateTime: not null }
        && c.IsCanceled != true
        && c.Active != false
        && c.StartDateTime > now
        && !IsFull(c)
        && !(c.WebCapacity is { } wc && c.WebBooked is { } wb && wb >= wc);

    public static bool IsFull(Class c) => c.MaxCapacity is { } max && c.TotalBooked is { } booked && booked >= max;

    public static StudioClassDto ToDto(Class c)
    {
        int? left = c.MaxCapacity is { } m && c.TotalBooked is { } b ? Math.Max(0, m - b) : null;
        if (c.WebCapacity is { } wc && c.WebBooked is { } wb)
            left = left is null ? Math.Max(0, wc - wb) : Math.Min(left.Value, Math.Max(0, wc - wb));
        return new StudioClassDto(
            c.Id!.Value, c.ClassDescription?.Name, c.ClassDescription?.Description,
            c.Staff?.Name ?? c.Staff?.DisplayName, c.Location?.Id, c.Location?.Name,
            c.StartDateTime!.Value, c.EndDateTime!.Value, left);
    }

    /// <summary>Reads classes for the studio days [fromDay, toDay]; with classIds, only those classes.</summary>
    public async Task<(List<Class> Classes, bool Complete)> FetchClassesAsync(
        SiteTime site, DateOnly fromDay, DateOnly toDay, IReadOnlyList<int>? classIds, bool staff, CancellationToken ct)
    {
        var start = site.StartOfDay(fromDay);
        var end = site.StartOfDay(toDay.AddDays(1));
        var (raw, complete) = await PageAll<Class>(async (offset, limit) =>
        {
            var res = await _gw.ReadAsync((token, c) => _gw.Client.ClassApi.GetClasses(
                new MindbodyPublicApi.Requests.ClassApi.GetClassesOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    RequestStartDateTime = start,
                    RequestEndDateTime = end,
                    RequestHideCanceledClasses = true,
                    RequestSchedulingWindow = true,
                    RequestClassIds = classIds,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, staff ? null : MindbodyGateway.NoAuthorization, c), ct, needsStaffToken: staff);
            return (res.Classes, res.PaginationResponse?.TotalResults);
        });
        // class times are studio wall-clock time without an offset: turn them into real instants
        var classes = raw.Select(c => c with
        {
            StartDateTime = c.StartDateTime is { } s ? site.FromWall(s) : null,
            EndDateTime = c.EndDateTime is { } e ? site.FromWall(e) : null,
        }).ToList();
        return (classes, complete);
    }

    // ---- session types and start times ----------------------------------------------------------------------------

    /// <summary>All appointment session types the studio offers online. Source of truth for any session type id.</summary>
    public async Task<List<SessionType>> ListAppointmentSessionTypesAsync(CancellationToken ct)
    {
        var (all, complete) = await PageAll<SessionType>(async (offset, limit) =>
        {
            var res = await _gw.ReadAsync((token, c) => _gw.Client.SiteApi.GetSessionTypes(
                new MindbodyPublicApi.Requests.SiteApi.GetSessionTypesOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    RequestOnlineOnly = true,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, MindbodyGateway.NoAuthorization, c), ct, needsStaffToken: false);
            return (res.SessionTypes, res.PaginationResponse?.TotalResults);
        });
        if (!complete) throw new StudioException(503, "The list of session types could not be read completely.");
        return all.Where(t => t.Id is not null && t.Type is { } ty && ty.Is("Appointment")).ToList();
    }

    public async Task<SessionType> GetSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var types = await ListAppointmentSessionTypesAsync(ct);
        return types.FirstOrDefault(t => t.Id == sessionTypeId)
            ?? throw new StudioException(404, $"Session type {sessionTypeId} does not exist.");
    }

    public static int LengthMinutes(SessionType t) =>
        t.DefaultTimeLength is > 0 ? t.DefaultTimeLength.Value
        : t.StaffTimeLength is > 0 ? t.StaffTimeLength.Value
        : throw new StudioException(422, "This session type has no defined length, so its times cannot be listed.");

    /// <summary>The time-of-day grid at which sessions of a type may start (the studio's business-hour increments).</summary>
    public async Task<List<TimeOnly>> GetStartGridAsync(int sessionTypeId, CancellationToken ct)
    {
        var res = await _gw.ReadAsync((token, c) => _gw.Client.AppointmentApi.GetActiveSessionTimes(
            new MindbodyPublicApi.Requests.AppointmentApi.GetActiveSessionTimesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId],
            }, MindbodyGateway.NoAuthorization, c), ct, needsStaffToken: false);
        var strings = res.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
            ?? res.SessionTypeActiveSessionTimes?.FirstOrDefault()?.ActiveSessionTimes
            ?? [];
        var grid = new List<TimeOnly>();
        foreach (var s in strings)
        {
            if (!TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
                throw new StudioException(502, "The studio returned a start time that could not be read.");
            grid.Add(t);
        }
        grid.Sort();
        return grid;
    }

    public async Task<StudioSlotListDto> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (to < from) throw new StudioException(400, "'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber >= MaxSlotDays) throw new StudioException(400, "The range may not exceed 3660 days.");

        var type = await GetSessionTypeAsync(sessionTypeId, ct);
        var length = TimeSpan.FromMinutes(LengthMinutes(type));
        var grid = await GetStartGridAsync(sessionTypeId, ct);
        var site = await _siteTime.GetAsync(ct);

        var slots = new List<StudioSlotDto>();
        for (var day = from; day <= to; day = day.AddDays(1))
            foreach (var time in grid)
                if (site.TryLocal(day, time, out var start))
                    slots.Add(new StudioSlotDto(start, start + length));
        return new StudioSlotListDto(sessionTypeId, slots);
    }

    // ---- trainers -------------------------------------------------------------------------------------------------

    public async Task<StudioTrainerListDto> ListTrainersAsync(CancellationToken ct)
    {
        var (staff, complete) = await PageAll<Staff>(async (offset, limit) =>
        {
            var res = await _gw.ReadAsync((token, c) => _gw.Client.StaffApi.GetStaff(
                new MindbodyPublicApi.Requests.StaffApi.GetStaffOperationRequest
                {
                    SiteId = _gw.SiteId,
                    Authorization = token,
                    RequestIncludeInactive = true,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, cancellationToken: c), ct);
            return (res.StaffMembers, res.PaginationResponse?.TotalResults);
        });

        var trainers = staff.Where(s => s.ClassTeacher == true || s.AppointmentInstructor == true).ToList();
        // Without the staff-contact permission Mindbody silently returns only the public fields.
        if (trainers.Count > 0 && trainers.All(s => string.IsNullOrWhiteSpace(s.Email) && string.IsNullOrWhiteSpace(s.MobilePhone)
                && string.IsNullOrWhiteSpace(s.HomePhone) && string.IsNullOrWhiteSpace(s.WorkPhone) && string.IsNullOrWhiteSpace(s.Address)))
            throw new StudioException(503, "The studio account is not permitted to read staff contact details.");

        return new StudioTrainerListDto(trainers.Select(s => new StudioTrainerDto(
            s.Id, s.FirstName, s.LastName, s.DisplayName ?? s.Name, s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone,
            s.Address, s.City, s.State, s.PostalCode, s.Country, s.Bio, s.ImageUrl,
            s.Active, s.ClassTeacher, s.AppointmentInstructor)).ToList(), complete);
    }
}
