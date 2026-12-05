using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Reads from Mindbody: classes, session times, trainers and the lists a booking is checked against.</summary>
public class StudioQueryService
{
    private const int PageSize = 100;
    private const int MaxPages = 20;
    public const int MaxRangeDays = 62;
    private static readonly TimeSpan ListCacheTtl = TimeSpan.FromMinutes(5);

    private readonly StudioGateway _gateway;
    private readonly IMemoryCache _cache;

    public StudioQueryService(StudioGateway gateway, IMemoryCache cache)
    {
        _gateway = gateway;
        _cache = cache;
    }

    // ---- paging ----

    /// <summary>Walks pages by hand, with a page cap. The result says whether the walk reached the end.</summary>
    private static async Task<(List<TItem> Items, bool Complete, int NextOffset)> WalkAsync<TPage, TItem>(
        Func<int, Task<TPage>> fetch, Func<TPage, IReadOnlyList<TItem>?> items, Func<TPage, int?> total)
    {
        var all = new List<TItem>();
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var response = await fetch(offset);
            var list = items(response) ?? Array.Empty<TItem>();
            all.AddRange(list);
            offset += list.Count;
            var totalResults = total(response);
            if (list.Count == 0 || (totalResults.HasValue ? offset >= totalResults.Value : list.Count < PageSize))
            {
                return (all, true, offset);
            }
        }
        return (all, false, offset);
    }

    // ---- dates ----

    public static (DateTime From, DateTime To) ResolveRange(string? from, string? to, DateTime todaySite)
    {
        var f = ParseDate(from, "from") ?? todaySite.Date;
        var t = ParseDate(to, "to") ?? f.AddDays(7);
        if (t < f) throw new StudioException(400, "'from' must not be after 'to'.");
        if ((t - f).TotalDays > MaxRangeDays) throw new StudioException(400, $"The range may span at most {MaxRangeDays} days.");
        return (f, t);
    }

    public static DateTime? ParseDate(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (DateTime.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            return d.Date;
        }
        throw new StudioException(400, $"'{name}' must be a date in the form yyyy-MM-dd.");
    }

    public async Task<DateTime> TodayAsync(TimeZoneInfo zone) => await Task.FromResult(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).Date);

    // ---- classes ----

    /// <summary>A class a shopper can attend: active, not cancelled, an ordinary class, not started, not full online.</summary>
    public static bool IsAttendable(MindbodyPublicApi.Models.Class c, DateTime nowSite)
    {
        if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) return false;
        if (c.Active != true || c.IsCanceled == true) return false;
        var scheduleType = c.ClassDescription?.Program?.ScheduleType;
        if (scheduleType != null && !scheduleType.Is("Class")) return false;
        if (c.StartDateTime.Value.DateTime <= nowSite) return false;
        var capacity = c.WebCapacity ?? c.MaxCapacity;
        var booked = c.WebCapacity.HasValue ? c.WebBooked : c.TotalBooked;
        if (capacity.HasValue && booked.HasValue && capacity.Value > 0 && booked.Value >= capacity.Value) return false;
        return true;
    }

    public static StudioClassDto ToDto(MindbodyPublicApi.Models.Class c, TimeZoneInfo zone) => new()
    {
        Id = c.Id!.Value,
        Name = c.ClassDescription?.Name,
        Description = c.ClassDescription?.Description,
        StartTime = StudioGateway.Iso(StudioGateway.FromSiteWallClock(c.StartDateTime!.Value, zone)),
        EndTime = StudioGateway.Iso(StudioGateway.FromSiteWallClock(c.EndDateTime!.Value, zone)),
        LocationId = c.Location?.Id,
        LocationName = c.Location?.Name,
        TrainerId = c.Staff?.Id,
        TrainerName = c.Staff?.DisplayName ?? c.Staff?.Name,
    };

    public async Task<StudioClassListResponse> ListClassesAsync(string? from, string? to, Guid correlationId, CancellationToken requestAborted)
    {
        using var deadline = StudioGateway.StartDeadline(requestAborted);
        var ct = deadline.Token;
        var zone = await _gateway.GetSiteZoneAsync(ct);
        var nowSite = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime;
        var (f, t) = ResolveRange(from, to, nowSite.Date);

        // Mindbody honours the offset of the instants it is sent: ask for the studio's local day boundaries.
        var start = StudioGateway.LocalToOffset(f, zone);
        var end = StudioGateway.LocalToOffset(t.AddDays(1).AddSeconds(-1), zone);

        var walk = await WalkAsync(
            offset => _gateway.ReadAsync((token, c) => _gateway.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestStartDateTime = start,
                RequestEndDateTime = end,
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: c), ct),
            r => r.Classes,
            r => r.PaginationResponse?.TotalResults);

        var response = new StudioClassListResponse(correlationId)
        {
            From = f.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            To = t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            Partial = !walk.Complete,
            NextOffset = walk.Complete ? null : walk.NextOffset,
        };
        response.Classes = walk.Items
            .Where(c => IsAttendable(c, nowSite))
            .Where(c => c.StartDateTime!.Value.DateTime.Date >= f && c.StartDateTime!.Value.DateTime.Date <= t)
            .OrderBy(c => c.StartDateTime!.Value.DateTime)
            .ThenBy(c => c.Id)
            .Select(c => ToDto(c, zone))
            .ToList();
        return response;
    }

    /// <summary>Reads one class by id. A shopper sees only attendable classes; staff see any class that is not cancelled.</summary>
    public async Task<MindbodyPublicApi.Models.Class> GetClassAsync(int classId, bool shopperView, TimeZoneInfo zone, CancellationToken ct)
    {
        var today = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).Date;
        var response = await _gateway.ReadAsync((token, c) => _gateway.Client.ClassApi.GetClasses(new GetClassesOperationRequest
        {
            SiteId = _gateway.SiteId,
            Authorization = token,
            RequestClassIds = [classId],
            RequestStartDateTime = StudioGateway.LocalToOffset(today.AddDays(-1), zone),
            RequestEndDateTime = StudioGateway.LocalToOffset(today.AddDays(365), zone),
            RequestHideCanceledClasses = true,
            RequestSchedulingWindow = shopperView,
            RequestLimit = 10,
        }, cancellationToken: c), ct);

        var match = response.Classes?.FirstOrDefault(c => c.Id == classId);
        var nowSite = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime;
        if (match == null || match.IsCanceled == true || match.StartDateTime is null || match.EndDateTime is null ||
            (shopperView && !IsAttendable(match, nowSite)))
        {
            throw new StudioException(404, "That class is not available to book.");
        }
        return match;
    }

    // ---- session types and slots ----

    public async Task<List<SessionType>> GetSessionTypesAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("studio:sessiontypes", out List<SessionType>? cached) && cached != null) return cached;
        var walk = await WalkAsync(
            offset => _gateway.ReadAsync((token, c) => _gateway.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestOnlineOnly = true,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: c), ct),
            r => r.SessionTypes,
            r => r.PaginationResponse?.TotalResults);
        if (walk.Complete) _cache.Set("studio:sessiontypes", walk.Items, ListCacheTtl);
        return walk.Items;
    }

    /// <summary>The appointment session type the studio offers; anything else is not a legal session type.</summary>
    public async Task<SessionType> RequireAppointmentTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var types = await GetSessionTypesAsync(ct);
        var match = types.FirstOrDefault(s => s.Id == sessionTypeId && s.Type != null && s.Type.Is("Appointment"));
        if (match == null)
        {
            throw new StudioException(404, "That is not a session type the studio offers.");
        }
        return match;
    }

    public static int LengthMinutes(SessionType type)
        => type.DefaultTimeLength ?? type.StaffTimeLength
           ?? throw new StudioException(502, "The studio did not report how long that session lasts.");

    public async Task<List<string>> GetStartIncrementsAsync(int sessionTypeId, CancellationToken ct)
    {
        var response = await _gateway.ReadAsync((token, c) => _gateway.Client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId],
            }, cancellationToken: c), ct);
        // the per-type list is always complete; the top-level list is paged
        return response.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes?.ToList()
               ?? response.ActiveSessionTimes?.ToList()
               ?? new List<string>();
    }

    public static bool TryParseTimeOfDay(string text, out TimeSpan time)
    {
        if (TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out time)) return true;
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
        {
            time = dto.TimeOfDay;
            return true;
        }
        return false;
    }

    public async Task<StudioSlotListResponse> ListSlotsAsync(int? sessionTypeId, string? from, string? to, Guid correlationId, CancellationToken requestAborted)
    {
        if (sessionTypeId is null) throw new StudioException(400, "'sessionTypeId' is required.");
        using var deadline = StudioGateway.StartDeadline(requestAborted);
        var ct = deadline.Token;
        var zone = await _gateway.GetSiteZoneAsync(ct);
        var today = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).Date;
        var f = ParseDate(from, "from") ?? throw new StudioException(400, "'from' is required (yyyy-MM-dd).");
        var t = ParseDate(to, "to") ?? throw new StudioException(400, "'to' is required (yyyy-MM-dd).");
        if (t < f) throw new StudioException(400, "'from' must not be after 'to'.");
        if ((t - f).TotalDays > MaxRangeDays) throw new StudioException(400, $"The range may span at most {MaxRangeDays} days.");

        var type = await RequireAppointmentTypeAsync(sessionTypeId.Value, ct);
        var minutes = LengthMinutes(type);
        var increments = await GetStartIncrementsAsync(sessionTypeId.Value, ct);

        var times = new List<TimeSpan>();
        foreach (var text in increments)
        {
            if (!TryParseTimeOfDay(text, out var tod))
            {
                throw new StudioException(502, "The studio returned a session time that could not be read.");
            }
            times.Add(tod);
        }
        times.Sort();

        var response = new StudioSlotListResponse(correlationId) { SessionTypeId = sessionTypeId.Value, SessionTypeName = type.Name };
        for (var day = f; day <= t; day = day.AddDays(1))
        {
            foreach (var tod in times)
            {
                var local = day.Add(tod);
                if (zone.IsInvalidTime(local)) continue; // this wall-clock time does not exist on a spring-forward day
                var start = StudioGateway.LocalToOffset(local, zone);
                var end = start.AddMinutes(minutes);
                response.Slots.Add(new StudioSlotDto { StartTime = StudioGateway.Iso(start), EndTime = StudioGateway.Iso(end.ToOffset(zone.GetUtcOffset(end.UtcDateTime))) });
            }
        }
        return response;
    }

    // ---- trainers ----

    public async Task<StudioTrainerListResponse> ListTrainersAsync(Guid correlationId, CancellationToken requestAborted)
    {
        using var deadline = StudioGateway.StartDeadline(requestAborted);
        var ct = deadline.Token;
        var walk = await WalkAsync(
            offset => _gateway.ReadAsync((token, c) => _gateway.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: c), ct),
            r => r.StaffMembers,
            r => r.PaginationResponse?.TotalResults);

        // Only an explicit allow-list of contact fields leaves here: never pay rates, employment or settings data.
        return new StudioTrainerListResponse(correlationId)
        {
            Partial = !walk.Complete,
            NextOffset = walk.Complete ? null : walk.NextOffset,
            Trainers = walk.Items
                .Where(s => s.Id.HasValue && s.Active != false && (s.ClassTeacher == true || s.AppointmentInstructor == true))
                .OrderBy(s => s.LastName).ThenBy(s => s.FirstName)
                .Select(s => new StudioTrainerDto
                {
                    Id = s.Id!.Value,
                    FirstName = s.FirstName,
                    LastName = s.LastName,
                    DisplayName = s.DisplayName ?? s.Name,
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
                    ImageUrl = s.ImageUrl,
                    TeachesClasses = s.ClassTeacher == true,
                    TakesAppointments = s.AppointmentInstructor == true,
                }).ToList(),
        };
    }

    // ---- lookups used before a first booking ----

    public async Task<List<Location>> GetLocationsAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("studio:locations", out List<Location>? cached) && cached != null) return cached;
        var walk = await WalkAsync(
            offset => _gateway.ReadAsync((token, c) => _gateway.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: c), ct),
            r => r.Locations,
            r => r.PaginationResponse?.TotalResults);
        if (walk.Complete) _cache.Set("studio:locations", walk.Items, ListCacheTtl);
        return walk.Items;
    }

    public async Task<List<string>> GetReferralTypesAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("studio:referrals", out List<string>? cached) && cached != null) return cached;
        var response = await _gateway.ReadAsync((token, c) => _gateway.Client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = _gateway.SiteId, Authorization = token }, cancellationToken: c), ct);
        var list = response.ReferralTypes?.ToList() ?? new List<string>();
        _cache.Set("studio:referrals", list, ListCacheTtl);
        return list;
    }

    /// <summary>The bookable (staff, location, start) combinations of a session type on one studio day.</summary>
    public async Task<List<Availability>> GetAvailabilitiesAsync(int sessionTypeId, int locationId, long staffId, DateTime day,
        TimeZoneInfo zone, CancellationToken ct)
    {
        var start = StudioGateway.LocalToOffset(day.Date, zone);
        var walk = await WalkAsync(
            offset => _gateway.ReadAsync((token, c) => _gateway.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _gateway.SiteId,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId],
                RequestLocationIds = [locationId],
                RequestStaffIds = [staffId],
                RequestStartDate = start,
                RequestEndDate = start,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, cancellationToken: c), ct),
            r => r.Availabilities,
            r => r.PaginationResponse?.TotalResults);
        if (!walk.Complete)
        {
            throw new StudioException(502, "The studio's availability could not be fully read; try again.");
        }
        return walk.Items;
    }
}
