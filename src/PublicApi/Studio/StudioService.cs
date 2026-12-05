using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio features. Every Mindbody call goes through <see cref="MindbodyGateway"/>; every handler
/// shares one total budget (<see cref="MindbodyGateway.Budget"/>).
/// </summary>
public sealed partial class StudioService
{
    private const int PageSize = 200;

    private readonly MindbodyGateway _gw;
    private readonly SiteClock _clock;
    private readonly CatalogContext _db;
    private readonly UserManager<ApplicationUser> _users;
    private readonly ILogger<StudioService> _logger;

    public StudioService(MindbodyGateway gw, SiteClock clock, CatalogContext db, UserManager<ApplicationUser> users, ILogger<StudioService> logger)
    {
        _gw = gw;
        _clock = clock;
        _db = db;
        _users = users;
        _logger = logger;
    }

    // ---------------------------------------------------------------- paging

    private sealed record Page<T>(IReadOnlyList<T> Items, int? Total, int ReturnedCount);

    /// <summary>
    /// Walks offset pages until the provider has no more, the page cap or <paramref name="stopWhen"/>.
    /// <c>Truncated</c> is true when more results exist than were read.
    /// </summary>
    private async Task<(List<T> Items, bool Truncated, int? NextOffset, int? Total)> ReadPages<T>(
        Func<int, Task<Page<T>>> fetch, int startOffset, Func<T, bool>? stopWhen = null)
    {
        var items = new List<T>();
        var offset = startOffset;
        int? total = null;
        var maxPages = Math.Max(1, _gw.Options.MaxPages);
        for (var page = 0; page < maxPages; page++)
        {
            var p = await fetch(offset);
            total = p.Total ?? total;
            items.AddRange(p.Items);
            offset += p.ReturnedCount;
            if (stopWhen is not null && p.Items.Any(stopWhen)) return (items, false, null, total);
            var more = p.ReturnedCount > 0 && (total is null ? p.ReturnedCount >= PageSize : offset < total);
            if (!more) return (items, false, null, total);
        }
        return (items, true, offset, total);
    }

    private static string Id(string prefix, params object?[] parts) =>
        prefix + string.Join(":", parts.Select(p => Convert.ToString(p, CultureInfo.InvariantCulture)));

    // ---------------------------------------------------------------- classes

    private async Task<(List<Class> Items, bool Truncated, int? NextOffset)> ReadClasses(
        DateOnly from, DateOnly to, IReadOnlyList<int>? classIds, string? viewerClientId, bool shopperView, int offset, CancellationToken ct)
    {
        var zone = await _clock.GetZoneAsync(ct);
        var (items, truncated, next, _) = await ReadPages<Class>(async off =>
        {
            var r = await _gw.Read("GetClasses", (c, token) => c.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                // ClassDate only; the digits of the instant are the calendar date.
                RequestStartDateTime = SiteClock.StartOfDay(from, zone),
                RequestEndDateTime = SiteClock.StartOfDay(to, zone),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = shopperView,
                RequestClientId = viewerClientId,
                RequestClassIds = classIds,
                RequestLimit = PageSize,
                RequestOffset = off,
            }, cancellationToken: ct), ct);
            var list = (IReadOnlyList<Class>)(r.Classes ?? new List<Class>());
            return new Page<Class>(list, r.PaginationResponse?.TotalResults, list.Count);
        }, offset);
        return (items, truncated, next);
    }

    /// <summary>Mindbody class times carry a placeholder offset; the digits are the studio's wall clock.</summary>
    private static DateTimeOffset? Local(DateTimeOffset? raw, TimeZoneInfo zone) =>
        raw is null ? null : SiteClock.FromWallClock(SiteClock.WallClockDigits(raw.Value), zone);

    private static int? SpotsLeft(Class c)
    {
        int? left = null;
        if (c.MaxCapacity is int max && c.TotalBooked is int booked) left = Math.Max(0, max - booked);
        if (c.WebCapacity is int web && c.WebBooked is int webBooked)
        {
            var w = Math.Max(0, web - webBooked);
            left = left is null ? w : Math.Min(left.Value, w);
        }
        return left;
    }

    /// <summary>A class shoppers can attend: running, active, open for booking, with room, not yet started.</summary>
    private static bool Offered(Class c, TimeZoneInfo zone, DateTimeOffset now, bool shopperView)
    {
        if (c.Id is null || c.StartDateTime is null || c.EndDateTime is null) return false;
        if (c.IsCanceled == true || c.Active == false) return false;
        if (shopperView && c.IsAvailable == false) return false;
        if (SpotsLeft(c) is 0) return false;
        var start = Local(c.StartDateTime, zone);
        return start is not null && start > now;
    }

    public async Task<StudioClassListResponse> ListClassesAsync(string? username, DateOnly? from, DateOnly? to, int? offset, CancellationToken requestAborted)
    {
        using var cts = _gw.Budget(requestAborted);
        var ct = cts.Token;
        var zone = await _clock.GetZoneAsync(ct);
        var today = await _clock.TodayAsync(ct);
        var f = from ?? today;
        var t = to ?? (from is null ? today.AddDays(7) : f.AddDays(7));
        if (t < f) throw new StudioException(400, "'to' must not be before 'from'.");
        if (offset is < 0) throw new StudioException(400, "'offset' must not be negative.");

        var viewer = username is null ? null : (await _db.StudioClientLinks.FindAsync(new object[] { username }, ct))?.MindbodyClientId;
        var (items, truncated, next) = await ReadClasses(f, t, null, viewer, true, offset ?? 0, ct);

        var now = DateTimeOffset.UtcNow;
        var result = new List<StudioClassDto>();
        foreach (var c in items)
        {
            if (!Offered(c, zone, now, true)) continue;
            var start = Local(c.StartDateTime, zone)!.Value;
            var end = Local(c.EndDateTime, zone)!.Value;
            var d = DateOnly.FromDateTime(start.DateTime);
            if (d < f || d > t) continue;
            result.Add(new StudioClassDto(c.Id!.Value, c.ClassDescription?.Name, start, end,
                c.Staff?.DisplayName ?? c.Staff?.Name, c.Location?.Name, SpotsLeft(c)));
        }
        result.Sort((a, b) => a.StartTime.CompareTo(b.StartTime));
        return new StudioClassListResponse(result, truncated, next);
    }

    // ---------------------------------------------------------------- session times

    private async Task<SessionType> RequireAppointmentSessionType(int sessionTypeId, CancellationToken ct)
    {
        var (items, truncated, _, _) = await ReadPages<SessionType>(async off =>
        {
            var r = await _gw.Read("GetSessionTypes", (c, token) => c.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestOnlineOnly = true,
                RequestLimit = PageSize,
                RequestOffset = off,
            }, cancellationToken: ct), ct);
            var list = (IReadOnlyList<SessionType>)(r.SessionTypes ?? new List<SessionType>());
            return new Page<SessionType>(list, r.PaginationResponse?.TotalResults, list.Count);
        }, 0, s => s.Id == sessionTypeId);

        var found = items.FirstOrDefault(s => s.Id == sessionTypeId);
        if (found is null)
        {
            if (truncated) throw new StudioException(503, "The session types could not be fully read. Try again.");
            throw new StudioException(404, "That session type is not offered.");
        }
        if (found.Type is null || !found.Type.Is("Appointment"))
            throw new StudioException(404, "That session type is not a one-to-one session.");
        return found;
    }

    public async Task<StudioSlotListResponse> ListSlotsAsync(int? sessionTypeId, DateOnly? from, DateOnly? to, CancellationToken requestAborted)
    {
        if (sessionTypeId is null) throw new StudioException(400, "'sessionTypeId' is required.");
        if (from is null || to is null) throw new StudioException(400, "'from' and 'to' dates are required.");
        if (to < from) throw new StudioException(400, "'to' must not be before 'from'.");

        using var cts = _gw.Budget(requestAborted);
        var ct = cts.Token;
        var zone = await _clock.GetZoneAsync(ct);
        var type = await RequireAppointmentSessionType(sessionTypeId.Value, ct);
        var length = type.DefaultTimeLength ?? type.StaffTimeLength;
        if (length is null or <= 0)
            throw new StudioException(422, "That session type has no set length, so its times cannot be listed.");

        // Start increments for this session type; not trainer availability.
        var response = await _gw.Read("GetActiveSessionTimes", (c, token) => c.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestSessionTypeIds = new[] { sessionTypeId.Value },
            }, cancellationToken: ct), ct);

        var raw = response.SessionTypeActiveSessionTimes?
            .FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
            ?? new List<string>();
        var times = new List<TimeOnly>();
        foreach (var s in raw)
        {
            if (TimeOnly.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) times.Add(t);
            else if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)) times.Add(TimeOnly.FromDateTime(dt.DateTime));
            else throw new StudioException(502, "The studio returned session times we could not read.");
        }
        times.Sort();

        var slots = new List<StudioSlotDto>();
        var max = Math.Max(1, _gw.Options.MaxSlots);
        for (var day = from.Value; day <= to.Value; day = day.AddDays(1))
        {
            if (slots.Count + times.Count > max && slots.Count > 0)
                return new StudioSlotListResponse(sessionTypeId.Value, slots, true, day);
            foreach (var t in times)
            {
                var start = SiteClock.FromWallClock(day.ToDateTime(t), zone);
                if (start is null) continue; // that wall-clock time does not exist on a clock-change day
                slots.Add(new StudioSlotDto(start.Value, EndOf(day.ToDateTime(t), length.Value, zone)));
            }
        }
        return new StudioSlotListResponse(sessionTypeId.Value, slots, false, null);
    }

    /// <summary>The end is the start plus the length of the session, on the studio's clock.</summary>
    private static DateTimeOffset EndOf(DateTime startWallClock, int minutes, TimeZoneInfo zone)
    {
        var start = SiteClock.FromWallClock(startWallClock, zone)!.Value;
        return TimeZoneInfo.ConvertTime(start.AddMinutes(minutes), zone);
    }

    // ---------------------------------------------------------------- trainers

    public async Task<StudioTrainerListResponse> ListTrainersAsync(int? offset, CancellationToken requestAborted)
    {
        if (offset is < 0) throw new StudioException(400, "'offset' must not be negative.");
        using var cts = _gw.Budget(requestAborted);
        var ct = cts.Token;
        var (items, truncated, next, total) = await ReadPages<Staff>(async off =>
        {
            var r = await _gw.Read("GetStaff", (c, token) => c.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _gw.SiteId,
                Authorization = token,
                RequestIncludeInactive = true,
                RequestLimit = PageSize,
                RequestOffset = off,
            }, cancellationToken: ct), ct);
            var list = (IReadOnlyList<Staff>)(r.StaffMembers ?? new List<Staff>());
            return new Page<Staff>(list, r.PaginationResponse?.TotalResults, list.Count);
        }, offset ?? 0);

        var trainers = items
            .Where(s => s.Id is not null && (s.ClassTeacher == true || s.AppointmentInstructor == true))
            .Select(s => new StudioTrainerDto(s.Id!.Value, s.FirstName, s.LastName, s.Name, s.DisplayName, s.Email,
                s.HomePhone, s.MobilePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country,
                s.Active, s.ClassTeacher, s.AppointmentInstructor))
            .ToList();
        return new StudioTrainerListResponse(trainers, total, truncated, next);
    }
}
