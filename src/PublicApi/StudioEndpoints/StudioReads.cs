using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Everything the app only reads from the studio: classes, session times, trainers, reference lists.</summary>
public class StudioReads
{
    private const int PageSize = 100;
    private const int MaxPages = 20;
    private const int MaxRangeDays = 366;

    private readonly MindbodyGateway _gw;
    private readonly ILogger<StudioReads> _logger;
    private TimeZoneInfo? _zone;
    public TimeZoneInfo? CachedZone => _zone;

    public StudioReads(MindbodyGateway gw, ILogger<StudioReads> logger)
    {
        _gw = gw;
        _logger = logger;
    }

    // ---- site time zone ------------------------------------------------------------------

    /// <summary>The studio's own time zone; days ("today", a range) and session times are read in it.</summary>
    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        if (_zone is not null) return _zone;
        var siteId = int.TryParse(_gw.SiteId, out var id) ? id : (int?)null;
        var resp = await _gw.CallAsync((tok, c) => _gw.Client.SiteApi.GetSites(new GetSitesOperationRequest
        {
            Authorization = tok,
            RequestSiteIds = siteId is null ? null : [siteId.Value],
        }, SiteHeader(), c), ct);
        var name = resp.Sites?.FirstOrDefault(s => s.Id == siteId)?.TimeZone ?? resp.Sites?.FirstOrDefault()?.TimeZone;
        if (string.IsNullOrWhiteSpace(name) || !TryFindZone(name, out var zone))
            throw new StudioException(424, "The studio's time zone is not known.");
        return _zone = zone;
    }

    /// <summary>GetSites' request record has no SiteId member, but the studio still needs the header to match the token.</summary>
    private MindbodyPublicApi.Core.RequestOptions SiteHeader() => new()
    {
        Hooks = [MindbodyPublicApi.Core.Hooks.SdkHook.OnRequest((req, _) => req.Headers.TryAddWithoutValidation("SiteId", _gw.SiteId))],
    };

    private static bool TryFindZone(string name, out TimeZoneInfo zone)
    {
        try { zone = TimeZoneInfo.FindSystemTimeZoneById(name); return true; }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            if (TimeZoneInfo.TryConvertWindowsIdToIanaId(name, out var iana))
            {
                try { zone = TimeZoneInfo.FindSystemTimeZoneById(iana); return true; } catch { }
            }
            zone = TimeZoneInfo.Utc;
            return false;
        }
    }

    public static DateTimeOffset AtZone(DateTime clock, TimeZoneInfo zone)
    {
        var unspecified = DateTime.SpecifyKind(clock, DateTimeKind.Unspecified);
        return new DateTimeOffset(unspecified, zone.GetUtcOffset(unspecified));
    }

    // ---- paging ---------------------------------------------------------------------------

    public static async Task<(List<T> Items, bool Truncated, int Total)> PagedAsync<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> page)
    {
        var all = new List<T>();
        int? total = null;
        for (var p = 0; p < MaxPages; p++)
        {
            var (items, t) = await page(all.Count, PageSize);
            total = t ?? total;
            if (items is null || items.Count == 0) return (all, false, total ?? all.Count);
            all.AddRange(items);
            if (total is not null && all.Count >= total) return (all, false, total.Value);
            if (total is null && items.Count < PageSize) return (all, false, all.Count);
        }
        return (all, true, total ?? all.Count);
    }

    // ---- classes --------------------------------------------------------------------------

    public async Task<StudioClassListResponse> ListClassesAsync(DateOnly? from, DateOnly? to, string? clientId,
        Guid correlationId, CancellationToken ct)
    {
        TimeZoneInfo zone;
        try { zone = await GetZoneAsync(ct); }
        catch (StudioException) when (from is not null && to is not null) { zone = TimeZoneInfo.Utc; }
        catch (StudioException ex)
        {
            _logger.LogWarning(ex, "Site time zone unavailable; reading default days in UTC");
            zone = TimeZoneInfo.Utc;
        }

        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_gw.UtcNow, zone).DateTime);
        var f = from ?? today;
        var t = to ?? (from is null ? today.AddDays(7) : f.AddDays(7));
        if (t < f) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (t.DayNumber - f.DayNumber > MaxRangeDays) throw StudioException.BadRequest($"The range may span at most {MaxRangeDays} days.");

        var start = AtZone(f.ToDateTime(TimeOnly.MinValue), zone);
        var end = AtZone(t.AddDays(1).ToDateTime(TimeOnly.MinValue), zone);
        var (classes, truncated, total) = await ReadClassesAsync(null, start, end, clientId, ct);

        var now = _gw.UtcNow;
        var list = classes
            .Where(c => IsOffered(c, admin: false) && c.StartDateTime is { } s && s > now && s >= start && s < end)
            .OrderBy(c => c.StartDateTime)
            .Select(c => ToDto(c, zone))
            .ToList();
        return new StudioClassListResponse(correlationId, list, truncated, total);
    }

    public Task<(List<Class> Items, bool Truncated, int Total)> ReadClassesAsync(IReadOnlyList<int>? ids,
        DateTimeOffset? start, DateTimeOffset? end, string? clientId, CancellationToken ct) =>
        PagedAsync<Class>(async (offset, limit) =>
        {
            var r = await _gw.CallAsync((tok, c) => _gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = tok,
                RequestClassIds = ids,
                RequestStartDateTime = start,
                RequestEndDateTime = end,
                RequestClientId = clientId,
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c), ct);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        });

    /// <summary>
    /// The one rule for "a class a shopper can attend" - used by the list and re-applied before every booking.
    /// An administrator may place a shopper in any class of the timetable that is not cancelled.
    /// </summary>
    public static bool IsOffered(Class c, bool admin)
    {
        if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) return false;
        if (c.IsCanceled == true) return false;
        if (admin) return true;
        if (c.Active == false) return false;
        if (c.IsAvailable == false) return false;
        return !IsFull(c);
    }

    public static bool IsFull(Class c)
    {
        var capacity = c.WebCapacity is > 0 ? c.WebCapacity : c.MaxCapacity;
        return capacity is > 0 && c.TotalBooked >= capacity;
    }

    private static StudioClassDto ToDto(Class c, TimeZoneInfo zone)
    {
        var capacity = c.WebCapacity is > 0 ? c.WebCapacity : c.MaxCapacity;
        int? left = capacity is > 0 ? Math.Max(0, capacity.Value - (c.TotalBooked ?? 0)) : null;
        var trainer = c.Staff is null ? null : (c.Staff.DisplayName ?? c.Staff.Name ?? $"{c.Staff.FirstName} {c.Staff.LastName}".Trim());
        return new StudioClassDto(c.Id!.Value, c.ClassDescription?.Name,
            TimeZoneInfo.ConvertTime(c.StartDateTime!.Value, zone), TimeZoneInfo.ConvertTime(c.EndDateTime!.Value, zone),
            c.Location?.Id, c.Location?.Name, trainer, left);
    }

    // ---- session times --------------------------------------------------------------------

    /// <summary>The session types the studio offers for one-to-one sessions (I-2).</summary>
    public async Task<SessionType> RequireAppointmentSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var (types, truncated, _) = await PagedAsync<SessionType>(async (offset, limit) =>
        {
            var r = await _gw.CallAsync((tok, c) => _gw.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = tok,
                RequestOnlineOnly = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c), ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        });
        var match = types.FirstOrDefault(s => s.Id == sessionTypeId);
        if (match is null)
        {
            if (truncated) throw StudioException.Conflict("The studio's session types could not be fully read; please try again.");
            throw StudioException.NotFound($"The studio offers no bookable session type {sessionTypeId}.");
        }
        if (match.Type != Type1.Appointment)
            throw StudioException.BadRequest($"Session type {sessionTypeId} is not a one-to-one session.");
        if (match.ResourceRequired == true)
            throw StudioException.Conflict($"Session type {sessionTypeId} needs a resource and cannot be booked online.");
        return match;
    }

    public async Task<StudioSlotListResponse> ListSlotsAsync(int sessionTypeId, DateOnly from, DateOnly to, Guid correlationId, CancellationToken ct)
    {
        if (to < from) throw StudioException.BadRequest("'to' must not be before 'from'.");
        if (to.DayNumber - from.DayNumber > MaxRangeDays) throw StudioException.BadRequest($"The range may span at most {MaxRangeDays} days.");
        var type = await RequireAppointmentSessionTypeAsync(sessionTypeId, ct);
        var zone = await GetZoneAsync(ct);
        var times = await ReadGridAsync(sessionTypeId, ct);
        var minutes = type.DefaultTimeLength ?? throw new StudioException(424, "The studio does not state this session's length.");

        var slots = new List<StudioSlotDto>();
        for (var d = from; d <= to; d = d.AddDays(1))
        {
            foreach (var tod in times)
            {
                var start = AtZone(d.ToDateTime(TimeOnly.FromTimeSpan(tod)), zone);
                slots.Add(new StudioSlotDto(start, start.AddMinutes(minutes)));
            }
        }
        return new StudioSlotListResponse(correlationId, sessionTypeId, slots);
    }

    /// <summary>The studio's grid of possible start times (time of day) for the session type, ascending.</summary>
    public async Task<List<TimeSpan>> ReadGridAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await _gw.CallAsync((tok, c) => _gw.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = _gw.SiteId,
            Authorization = tok,
            RequestSessionTypeIds = [sessionTypeId],
        }, cancellationToken: c), ct);
        var raw = r.SessionTypeActiveSessionTimes?.Where(x => x.SessionTypeId == sessionTypeId)
            .SelectMany(x => x.ActiveSessionTimes ?? []) ?? [];
        var result = new SortedSet<TimeSpan>();
        foreach (var s in raw)
        {
            if (TryParseTimeOfDay(s, out var tod)) result.Add(tod);
            else _logger.LogWarning("Unreadable session time from the studio dropped: {Value}", s);
        }
        return result.ToList();
    }

    private static bool TryParseTimeOfDay(string? s, out TimeSpan tod)
    {
        tod = default;
        if (string.IsNullOrWhiteSpace(s)) return false;
        if (TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var ts) && ts >= TimeSpan.Zero && ts < TimeSpan.FromDays(1)) { tod = ts; return true; }
        if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.NoCurrentDateDefault, out var dt)) { tod = dt.TimeOfDay; return true; }
        return false;
    }

    // ---- appointments availability ---------------------------------------------------------

    public async Task<List<Availability>> ReadBookableAsync(int sessionTypeId, int locationId, DateTimeOffset dayStart, CancellationToken ct)
    {
        var (items, truncated, _) = await PagedAsync<Availability>(async (offset, limit) =>
        {
            var r = await _gw.CallAsync((tok, c) => _gw.Client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = tok,
                RequestSessionTypeIds = [sessionTypeId],
                RequestLocationIds = [locationId],
                RequestStartDate = dayStart,
                RequestEndDate = dayStart.AddDays(1),
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c), ct);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        });
        if (truncated) throw StudioException.Conflict("Trainer availability could not be fully read; please try again.");
        return items;
    }

    // ---- reference lists --------------------------------------------------------------------

    public async Task RequireLocationAsync(int locationId, CancellationToken ct)
    {
        var (locations, truncated, _) = await PagedAsync<Location>(async (offset, limit) =>
        {
            var r = await _gw.CallAsync((tok, c) => _gw.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = tok,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c), ct);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        });
        if (locations.All(l => l.Id != locationId))
        {
            if (truncated) throw StudioException.Conflict("The studio's locations could not be fully read; please try again.");
            throw StudioException.BadRequest($"The studio has no location {locationId}.");
        }
    }

    // ---- trainers ---------------------------------------------------------------------------

    public async Task<StudioTrainerListResponse> ListTrainersAsync(Guid correlationId, CancellationToken ct)
    {
        var (staff, truncated, total) = await PagedAsync<Staff>(async (offset, limit) =>
        {
            var r = await _gw.CallAsync((tok, c) => _gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = tok,
                RequestIncludeInactive = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c), ct);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        });
        var trainers = staff
            .Where(s => !(s.AppointmentInstructor == false && s.ClassTeacher == false))
            .Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.DisplayName ?? s.Name, s.Active,
                s.Email, s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country))
            .ToList();
        return new StudioTrainerListResponse(correlationId, trainers, truncated, total);
    }
}
