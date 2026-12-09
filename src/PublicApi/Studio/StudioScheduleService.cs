using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Models;
using MbProgram = MindbodyPublicApi.Models.Program;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Reads of the studio's schedule and catalogue. Nothing here is cached for the life of the process.</summary>
public sealed class StudioScheduleService
{
    private const int PageSize = 200;
    private const int MaxPages = 100;
    private const int MaxSlotRangeDays = 3700;

    private readonly MindbodyGateway _mb;
    private readonly SiteClock _clock;

    public StudioScheduleService(MindbodyGateway mb, SiteClock clock)
    {
        _mb = mb;
        _clock = clock;
    }

    // ---- paging -------------------------------------------------------------------------------------------------

    private async Task<(List<T> Items, bool Complete)> ReadAllAsync<T>(
        Func<int, CancellationToken, Task<(IReadOnlyList<T>? Items, int? Total)>> fetch, CancellationToken ct)
    {
        var all = new List<T>();
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var (items, total) = await fetch(offset, ct);
            if (items is null || items.Count == 0) return (all, true);
            all.AddRange(items);
            offset += items.Count;
            if (total is { } t && offset >= t) return (all, true);
            if (total is null && items.Count < PageSize) return (all, true);
        }

        return (all, false);
    }

    // ---- catalogue lookups --------------------------------------------------------------------------------------

    /// <summary>Programs offered online for classes.</summary>
    public async Task<HashSet<int>> GetOnlineClassProgramIdsAsync(CancellationToken ct)
    {
        var (programs, complete) = await ReadAllAsync<MbProgram>(async (offset, c) =>
        {
            var r = await _mb.CallAsync((t, k) => _mb.Client.SiteApi.GetPrograms(new GetProgramsOperationRequest
            {
                SiteId = _mb.SiteId, Authorization = t, RequestOnlineOnly = true, RequestScheduleType = RequestScheduleType.Class,
                RequestLimit = PageSize, RequestOffset = offset,
            }, cancellationToken: k), false, c);
            return (r.Programs, r.PaginationResponse?.TotalResults);
        }, ct);
        if (!complete) throw new StudioException(503, "The studio's programs could not be fully read; try again.", "StudioIncomplete");
        return programs.Where(p => p.Id.HasValue).Select(p => p.Id!.Value).ToHashSet();
    }

    public async Task<List<Location>> GetLocationsAsync(CancellationToken ct)
    {
        var (items, complete) = await ReadAllAsync<Location>(async (offset, c) =>
        {
            var r = await _mb.CallAsync((t, k) => _mb.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _mb.SiteId, Authorization = t, RequestLimit = PageSize, RequestOffset = offset,
            }, cancellationToken: k), false, c);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        }, ct);
        if (!complete) throw new StudioException(503, "The studio's locations could not be fully read; try again.", "StudioIncomplete");
        return items;
    }

    public async Task<List<SessionType>> GetOnlineSessionTypesAsync(CancellationToken ct)
    {
        var (items, complete) = await ReadAllAsync<SessionType>(async (offset, c) =>
        {
            var r = await _mb.CallAsync((t, k) => _mb.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _mb.SiteId, Authorization = t, RequestOnlineOnly = true, RequestLimit = PageSize, RequestOffset = offset,
            }, cancellationToken: k), false, c);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, ct);
        if (!complete) throw new StudioException(503, "The studio's session types could not be fully read; try again.", "StudioIncomplete");
        return items;
    }

    public async Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct)
    {
        var r = await _mb.CallAsync((t, k) => _mb.Client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        {
            SiteId = _mb.SiteId, Authorization = t, RequestIncludeInactive = false,
        }, cancellationToken: k), false, ct);
        return r.ReferralTypes ?? [];
    }

    public async Task<IReadOnlyList<string>> GetRequiredClientFieldsAsync(CancellationToken ct)
    {
        var r = await _mb.CallAsync((t, k) => _mb.Client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
        {
            SiteId = _mb.SiteId, Authorization = t,
        }, cancellationToken: k), false, ct);
        return r.RequiredClientFields ?? [];
    }

    // ---- classes ------------------------------------------------------------------------------------------------

    /// <summary>The shoppers' rule for a class: shown to clients, not cancelled, bookable online, in an online program, with room, not started.</summary>
    public static bool IsAttendable(Class c, HashSet<int> onlinePrograms, DateTime nowLocal) =>
        c.Id.HasValue
        && c.Active == true
        && c.IsCanceled != true
        && c.WebCapacity is > 0
        && (c.WebBooked ?? 0) < c.WebCapacity
        && (c.MaxCapacity is not { } max || (c.TotalBooked ?? 0) < max)
        && c.ClassDescription?.Program?.Id is { } programId && onlinePrograms.Contains(programId)
        && c.StartDateTime is { } start && start.DateTime > nowLocal;

    /// <summary>Reads timetable classes whose studio-local start date lies in [from, to].</summary>
    private async Task<(List<Class> Classes, bool Complete)> ReadClassesAsync(
        DateOnly from, DateOnly to, IReadOnlyList<int>? classIds, CancellationToken ct)
    {
        // Ask for a day more on each side (the studio may read the range as instants); the exact days are kept below.
        var start = new DateTimeOffset(from.AddDays(-1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var end = new DateTimeOffset(to.AddDays(2).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var (items, complete) = await ReadAllAsync<Class>(async (offset, c) =>
        {
            var r = await _mb.CallAsync((t, k) => _mb.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _mb.SiteId, Authorization = t, RequestStartDateTime = start, RequestEndDateTime = end,
                RequestHideCanceledClasses = classIds is null ? true : null, RequestSchedulingWindow = classIds is null ? true : null,
                RequestClassIds = classIds, RequestLimit = PageSize, RequestOffset = offset,
            }, cancellationToken: k), false, c);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        }, ct);

        // The API compares dates only and may return neighbouring days: keep exactly the requested studio-local days.
        var kept = items.Where(c => c.StartDateTime is { } s && DateOnly.FromDateTime(s.DateTime) >= from && DateOnly.FromDateTime(s.DateTime) <= to).ToList();
        return (kept, complete);
    }

    public async Task<ClassListResponse> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var nowLocal = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime;
        var today = DateOnly.FromDateTime(nowLocal);

        var first = from ?? today;
        var last = to ?? (from is null ? today.AddDays(7) : first.AddDays(7));
        if (last < first) throw new StudioException(400, "'to' must not be before 'from'.", "InvalidRange");

        var programs = await GetOnlineClassProgramIdsAsync(ct);
        var (classes, complete) = await ReadClassesAsync(first, last, null, ct);

        var result = classes
            .Where(c => IsAttendable(c, programs, nowLocal))
            .OrderBy(c => c.StartDateTime!.Value.DateTime)
            .Select(c => ToDto(c, zone))
            .ToList();
        return new ClassListResponse { From = first, To = last, IsComplete = complete, Classes = result };
    }

    /// <summary>Finds one class of the timetable by id (today and the next year, studio time). Null when there is none.</summary>
    public async Task<Class?> FindClassAsync(int classId, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);
        var (classes, complete) = await ReadClassesAsync(today.AddDays(-1), today.AddDays(366), [classId], ct);
        var found = classes.FirstOrDefault(c => c.Id == classId);
        if (found is null && !complete)
            throw new StudioException(503, "The timetable could not be fully read; try again.", "StudioIncomplete");
        return found;
    }

    public static StudioClassDto ToDto(Class c, TimeZoneInfo zone) => new()
    {
        Id = c.Id!.Value,
        Name = c.ClassDescription?.Name,
        Description = c.ClassDescription?.Description,
        StartTime = SiteClock.Stamp(c.StartDateTime!.Value, zone),
        EndTime = SiteClock.Stamp(c.EndDateTime ?? c.StartDateTime!.Value, zone),
        Trainer = c.Staff?.Name,
        LocationId = c.Location?.Id,
        LocationName = c.Location?.Name,
        ProgramName = c.ClassDescription?.Program?.Name,
        SpotsLeft = c.WebCapacity is { } wc ? Math.Max(0, wc - (c.WebBooked ?? 0)) : null,
    };

    // ---- session times ------------------------------------------------------------------------------------------

    public async Task<SlotListResponse> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (to < from) throw new StudioException(400, "'to' must not be before 'from'.", "InvalidRange");
        if (to.DayNumber - from.DayNumber > MaxSlotRangeDays)
            throw new StudioException(400, $"The date range is limited to {MaxSlotRangeDays} days.", "RangeTooLarge");

        var type = await RequireAppointmentSessionTypeAsync(sessionTypeId, ct);
        var length = type.DefaultTimeLength is > 0 ? type.DefaultTimeLength!.Value : throw new StudioException(422, "That session type has no length configured.", "NoLength");
        var zone = await _clock.GetZoneAsync(ct);

        var times = await GetStartTimesAsync(sessionTypeId, ct);

        var slots = new List<StudioSlotDto>(times.Count * (to.DayNumber - from.DayNumber + 1));
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var time in times)
            {
                var local = day.ToDateTime(time);
                if (zone.IsInvalidTime(local)) continue; // a time that does not exist on a spring-forward day
                var start = SiteClock.Stamp(local, zone);
                slots.Add(new StudioSlotDto { StartTime = start, EndTime = start.AddMinutes(length) });
            }
        }

        return new SlotListResponse { SessionTypeId = sessionTypeId, From = from, To = to, Slots = slots };
    }

    public async Task<SessionType> RequireAppointmentSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var types = await GetOnlineSessionTypesAsync(ct);
        var type = types.FirstOrDefault(t => t.Id == sessionTypeId && t.Type == Type1.Appointment);
        return type ?? throw new StudioException(404, "That session type is not offered for booking online.", "SessionTypeNotFound");
    }

    private async Task<List<TimeOnly>> GetStartTimesAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await _mb.CallAsync((t, k) => _mb.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = _mb.SiteId, Authorization = t, RequestSessionTypeIds = [sessionTypeId],
        }, cancellationToken: k), false, ct);

        // The per-type list is complete; the flat list is paged and only a fallback.
        var raw = r.SessionTypeActiveSessionTimes?.FirstOrDefault(g => g.SessionTypeId == sessionTypeId)?.ActiveSessionTimes ?? r.ActiveSessionTimes ?? [];
        var result = new List<TimeOnly>();
        foreach (var text in raw)
        {
            if (!TryParseTimeOfDay(text, out var time))
                throw new StudioException(502, "The studio sent a session time that could not be read.", "StudioBadResponse");
            result.Add(time);
        }

        return result.Distinct().OrderBy(t => t).ToList();
    }

    private static bool TryParseTimeOfDay(string? text, out TimeOnly time)
    {
        time = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (TimeOnly.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out time)) return true;
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dto))
        {
            time = TimeOnly.FromDateTime(dto.DateTime);
            return true;
        }

        return false;
    }

    // ---- trainers -----------------------------------------------------------------------------------------------

    public async Task<TrainerListResponse> ListTrainersAsync(CancellationToken ct)
    {
        var (staff, complete) = await ReadAllAsync<Staff>(async (offset, c) =>
        {
            var r = await _mb.CallAsync((t, k) => _mb.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _mb.SiteId, Authorization = t, RequestIncludeInactive = true, RequestLimit = PageSize, RequestOffset = offset,
            }, cancellationToken: k), false, c);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        }, ct);

        return new TrainerListResponse
        {
            IsComplete = complete,
            Trainers = staff.Select(s => new StudioTrainerDto
            {
                Id = s.Id, Name = s.Name, FirstName = s.FirstName, LastName = s.LastName, DisplayName = s.DisplayName,
                Active = s.Active, Email = s.Email, HomePhone = s.HomePhone, MobilePhone = s.MobilePhone, WorkPhone = s.WorkPhone,
                Address = s.Address, City = s.City, State = s.State, PostalCode = s.PostalCode, Country = s.Country,
                Bio = s.Bio, ImageUrl = s.ImageUrl, EmployeeId = s.EmpId,
            }).ToList(),
        };
    }
}
