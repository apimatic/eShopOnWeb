using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public record StudioClassDto
{
    public int Id { get; init; }
    public string? Name { get; init; }
    public DateTimeOffset StartTime { get; init; }
    public DateTimeOffset EndTime { get; init; }
    public int? LocationId { get; init; }
    public string? LocationName { get; init; }
    public string? Trainer { get; init; }
    public int? SpotsLeft { get; init; }
}

public record StudioSlotDto
{
    public string Date { get; init; } = string.Empty;
    public DateTimeOffset StartTime { get; init; }
    public DateTimeOffset EndTime { get; init; }
}

public record StudioTrainerDto
{
    public long Id { get; init; }
    public string? FirstName { get; init; }
    public string? LastName { get; init; }
    public string? DisplayName { get; init; }
    public bool Active { get; init; }
    public bool TeachesClasses { get; init; }
    public bool TakesAppointments { get; init; }
    public string? Email { get; init; }
    public string? HomePhone { get; init; }
    public string? MobilePhone { get; init; }
    public string? WorkPhone { get; init; }
    public string? Address { get; init; }
    public string? City { get; init; }
    public string? State { get; init; }
    public string? PostalCode { get; init; }
    public string? Country { get; init; }
    public string? Bio { get; init; }
}

/// <summary>The read side of the studio: classes, session times and trainers, plus the lookups booking relies on.</summary>
public class StudioReadService
{
    private const int PageSize = 200;
    private const int MaxPages = 100;
    public const int MaxRangeDays = 366;

    private readonly MindbodyGateway _gateway;
    private readonly SiteClock _clock;

    public StudioReadService(MindbodyGateway gateway, SiteClock clock)
    {
        _gateway = gateway;
        _clock = clock;
    }

    /// <summary>Reads every page of a list (never just the first one). A page cap guards against runaway paging.</summary>
    public static async Task<(List<T> Items, bool Partial)> ReadAllAsync<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> page)
    {
        var all = new List<T>();
        for (var i = 0; i < MaxPages; i++)
        {
            var (items, total) = await page(all.Count, PageSize);
            if (items is null || items.Count == 0)
            {
                return (all, false);
            }

            all.AddRange(items);
            if (total is not null ? all.Count >= total : items.Count < PageSize)
            {
                return (all, false);
            }
        }

        return (all, true);
    }

    // ---------------------------------------------------------------- classes

    public async Task<(List<StudioClassDto> Classes, bool Partial)> ListClassesAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var zone = await _clock.ZoneAsync(ct);
        var today = await _clock.TodayAsync(ct);
        var start = from ?? today;
        var end = to ?? (from is null ? today.AddDays(7) : start.AddDays(7));
        ValidateRange(start, end);

        var (classes, partial) = await FetchClassesAsync(start, end, null, ct);
        var now = DateTimeOffset.UtcNow;
        var result = new List<StudioClassDto>();
        foreach (var c in classes)
        {
            if (!CanShopperAttend(c))
            {
                continue;
            }

            var dto = ToDto(c, zone);
            if (dto is null || dto.EndTime <= now)
            {
                continue;
            }

            result.Add(dto);
        }

        return (result.OrderBy(c => c.StartTime).ThenBy(c => c.Id).ToList(), partial);
    }

    /// <summary>The classes a shopper can attend: on the timetable, not cancelled, bookable online and not full.</summary>
    public static bool CanShopperAttend(MindbodyPublicApi.Models.Class c) =>
        c.Id is not null
        && c.StartDateTime is not null
        && c.EndDateTime is not null
        && c.IsCanceled != true
        && c.Active != false
        && c.IsAvailable != false
        && !(c.WebCapacity is not null && c.WebCapacity <= 0)
        && !(c.MaxCapacity is not null && c.TotalBooked is not null && c.TotalBooked >= c.MaxCapacity)
        && !(c.WebCapacity is not null && c.WebBooked is not null && c.WebBooked >= c.WebCapacity);

    public static StudioClassDto? ToDto(MindbodyPublicApi.Models.Class c, TimeZoneInfo zone)
    {
        if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null)
        {
            return null;
        }

        int? left = null;
        if (c.WebCapacity is not null && c.WebBooked is not null)
        {
            left = Math.Max(0, c.WebCapacity.Value - c.WebBooked.Value);
        }

        if (c.MaxCapacity is not null && c.TotalBooked is not null)
        {
            var overall = Math.Max(0, c.MaxCapacity.Value - c.TotalBooked.Value);
            left = left is null ? overall : Math.Min(left.Value, overall);
        }

        return new StudioClassDto
        {
            Id = c.Id.Value,
            Name = c.ClassDescription?.Name,
            StartTime = SiteClock.FromWire(c.StartDateTime.Value, zone),
            EndTime = SiteClock.FromWire(c.EndDateTime.Value, zone),
            LocationId = c.Location?.Id,
            LocationName = c.Location?.Name,
            Trainer = c.Staff?.DisplayName ?? c.Staff?.Name,
            SpotsLeft = left,
        };
    }

    public async Task<(List<MindbodyPublicApi.Models.Class> Classes, bool Partial)> FetchClassesAsync(DateOnly start, DateOnly end, IReadOnlyList<int>? ids, CancellationToken ct)
    {
        var zone = await _clock.ZoneAsync(ct);
        return await ReadAllAsync(async (offset, limit) =>
        {
            var r = await _gateway.CallAsync("GetClasses", (c, token, t) => c.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                Authorization = token,
                SiteId = _gateway.SiteId,
                RequestStartDateTime = SiteClock.DateParam(start, zone),
                RequestEndDateTime = SiteClock.DateParam(end, zone),
                RequestClassIds = ids,
                RequestHideCanceledClasses = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: t), ct);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        });
    }

    /// <summary>Finds one class of the timetable by id (Mindbody needs a date window to look a class up).</summary>
    public async Task<MindbodyPublicApi.Models.Class?> FindClassAsync(int classId, CancellationToken ct)
    {
        var today = await _clock.TodayAsync(ct);
        var (classes, _) = await FetchClassesAsync(today.AddDays(-1), today.AddDays(MaxRangeDays), [classId], ct);
        return classes.FirstOrDefault(c => c.Id == classId);
    }

    // ---------------------------------------------------------------- session times

    public async Task<List<StudioSlotDto>> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        ValidateRange(from, to);
        var zone = await _clock.ZoneAsync(ct);
        var sessionType = await GetAppointmentSessionTypeAsync(sessionTypeId, ct);
        var minutes = sessionType.DefaultTimeLength ?? sessionType.StaffTimeLength;
        if (minutes is null or <= 0)
        {
            throw new StudioException(422, "This session type has no set length, so its session times cannot be worked out.");
        }

        var response = await _gateway.CallAsync("GetActiveSessionTimes", (c, token, t) => c.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            Authorization = token,
            SiteId = _gateway.SiteId,
            RequestSessionTypeIds = [sessionTypeId],
            RequestLimit = 1000,
        }, cancellationToken: t), ct);

        // the per-type list is the complete set; the merged list is paged
        var times = response.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes;
        if (times is null)
        {
            if (response.PaginationResponse?.TotalResults > response.ActiveSessionTimes?.Count)
            {
                throw new StudioException(424, "The studio's session times could not be read completely.");
            }

            times = response.ActiveSessionTimes;
        }

        var starts = (times ?? [])
            .Select(s => TimeOnly.TryParse(s, CultureInfo.InvariantCulture, out var tod) ? (TimeOnly?)tod : null)
            .Where(s => s is not null)
            .Select(s => s!.Value)
            .Distinct()
            .OrderBy(s => s)
            .ToList();

        var result = new List<StudioSlotDto>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            foreach (var start in starts)
            {
                var begin = SiteClock.FromSiteLocal(day.ToDateTime(start), zone);
                var finish = SiteClock.FromSiteLocal(begin.DateTime.AddMinutes(minutes.Value), zone);
                result.Add(new StudioSlotDto { Date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), StartTime = begin, EndTime = finish });
            }
        }

        return result;
    }

    public async Task<SessionType> GetAppointmentSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var (types, partial) = await ReadAllAsync(async (offset, limit) =>
        {
            var r = await _gateway.CallAsync("GetSessionTypes", (c, token, t) => c.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                Authorization = token,
                SiteId = _gateway.SiteId,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: t), ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        });

        var match = types.FirstOrDefault(s => s.Id == sessionTypeId);
        if (match is null)
        {
            throw partial
                ? new StudioException(424, "The studio's session types could not be read completely.")
                : new StudioException(404, "There is no such session type.");
        }

        if (!string.Equals(match.Type?.Value, "Appointment", StringComparison.OrdinalIgnoreCase))
        {
            throw new StudioException(422, "That session type is not a one-to-one session.");
        }

        return match;
    }

    public async Task<Location> GetLocationAsync(int locationId, CancellationToken ct)
    {
        var (locations, partial) = await ReadAllAsync(async (offset, limit) =>
        {
            var r = await _gateway.CallAsync("GetLocations", (c, token, t) => c.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                Authorization = token,
                SiteId = _gateway.SiteId,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: t), ct);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        });

        var match = locations.FirstOrDefault(l => l.Id == locationId);
        if (match is null)
        {
            throw partial
                ? new StudioException(424, "The studio's locations could not be read completely.")
                : new StudioException(422, "There is no such studio location.");
        }

        return match;
    }

    /// <summary>
    /// The availability an appointment must fall inside: same staff member, location and session type, starting no
    /// earlier than the availability and no later than its last bookable start.
    /// </summary>
    public async Task<bool> IsBookableAsync(int sessionTypeId, int locationId, long staffId, DateTimeOffset start, TimeZoneInfo zone, CancellationToken ct)
    {
        var local = TimeZoneInfo.ConvertTime(start, zone);
        var day = DateOnly.FromDateTime(local.DateTime);
        var (items, partial) = await ReadAllAsync(async (offset, limit) =>
        {
            var r = await _gateway.CallAsync("GetBookableItems", (c, token, t) => c.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                Authorization = token,
                SiteId = _gateway.SiteId,
                RequestSessionTypeIds = [sessionTypeId],
                RequestLocationIds = [locationId],
                RequestStaffIds = [staffId],
                RequestStartDate = SiteClock.DateParam(day, zone),
                RequestEndDate = SiteClock.DateParam(day, zone),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: t), ct);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        });

        if (partial)
        {
            throw new StudioException(424, "The studio's availability could not be read completely.");
        }

        foreach (var a in items)
        {
            if (a.Staff?.Id != staffId || a.Location?.Id != locationId || a.SessionType?.Id != sessionTypeId)
            {
                continue;
            }

            if (a.StartDateTime is null)
            {
                continue;
            }

            var from = SiteClock.FromWire(a.StartDateTime.Value, zone);
            var lastStart = a.BookableEndDateTime is not null
                ? SiteClock.FromWire(a.BookableEndDateTime.Value, zone)
                : (a.EndDateTime is not null ? SiteClock.FromWire(a.EndDateTime.Value, zone) : from);
            if (start >= from && start <= lastStart)
            {
                return true;
            }
        }

        return false;
    }

    // ---------------------------------------------------------------- trainers

    public async Task<(List<StudioTrainerDto> Trainers, bool Partial)> ListTrainersAsync(bool includeInactive, CancellationToken ct)
    {
        var (staff, partial) = await ReadAllAsync(async (offset, limit) =>
        {
            var r = await _gateway.CallAsync("GetStaff", (c, token, t) => c.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                Authorization = token,
                SiteId = _gateway.SiteId,
                RequestIncludeInactive = includeInactive,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: t), ct);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        });

        var trainers = staff
            .Where(s => s.Id is not null)
            .Select(s => new StudioTrainerDto
            {
                Id = s.Id!.Value,
                FirstName = s.FirstName,
                LastName = s.LastName,
                DisplayName = s.DisplayName ?? s.Name,
                Active = s.Active ?? false,
                TeachesClasses = s.ClassTeacher ?? false,
                TakesAppointments = s.AppointmentInstructor ?? false,
                Email = s.Email,
                HomePhone = s.HomePhone,
                MobilePhone = s.MobilePhone,
                WorkPhone = s.WorkPhone,
                Address = s.Address,
                City = s.City,
                State = s.State,
                PostalCode = s.PostalCode,
                Country = s.Country,
                Bio = s.Bio,
            })
            .OrderBy(s => s.LastName).ThenBy(s => s.FirstName).ThenBy(s => s.Id)
            .ToList();
        return (trainers, partial);
    }

    private static void ValidateRange(DateOnly from, DateOnly to)
    {
        if (to < from)
        {
            throw new StudioException(400, "'to' must not be earlier than 'from'.");
        }

        if (to.DayNumber - from.DayNumber > MaxRangeDays)
        {
            throw new StudioException(400, $"The range can span at most {MaxRangeDays} days.");
        }
    }
}
