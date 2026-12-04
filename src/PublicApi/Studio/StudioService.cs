using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Studio features: reads (classes, session times, trainers) and the shared Mindbody lookups. Bookings are in StudioService.Booking.cs.</summary>
public sealed partial class StudioService
{
    private const int PageSize = 100;
    private const int MaxPages = 20;
    private const int MaxRangeDays = 31;
    private static readonly TimeSpan StaleClaimAge = TimeSpan.FromMinutes(2);

    private readonly StudioGateway _gateway;
    private readonly CatalogContext _db;
    private readonly StudioSiteCache _site;
    private readonly ILogger<StudioService> _logger;

    public StudioService(StudioGateway gateway, CatalogContext db, StudioSiteCache site, ILogger<StudioService> logger)
    {
        _gateway = gateway;
        _db = db;
        _site = site;
        _logger = logger;
    }

    // ------------------------------------------------------------------ shared lookups

    /// <summary>Date filter for Mindbody. Every path that uses it has already resolved the studio zone (GetZoneAsync).</summary>
    private DateTimeOffset DateFilter(DateOnly date) => StudioTime.ForDateFilter(date, _site.Zone ?? TimeZoneInfo.Utc);

    private async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        if (_site.Zone is { } cached)
            return cached;

        int? siteId = null;
        var response = await _gateway.ReadAsync((c, token) =>
        {
            siteId = int.TryParse(c.SiteId, out var parsed) ? parsed : null;
            return c.Client.SiteApi.GetSites(new GetSitesOperationRequest
            {
                RequestSiteIds = siteId is { } sid ? new[] { sid } : null,
                Authorization = c.Authorization
            }, new MindbodyPublicApi.Core.RequestOptions
            {
                // GetSites has no SiteId member, but Mindbody still needs the site: send it as a header.
                Headers = new[] { new MindbodyPublicApi.Core.Models.HeaderParam("SiteId", c.SiteId) }
            }, token);
        }, ct);

        var site = response.Sites?.FirstOrDefault(s => s.Id == siteId) ?? response.Sites?.FirstOrDefault();
        TimeZoneInfo zone;
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(site?.TimeZone ?? throw new TimeZoneNotFoundException());
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            _logger.LogError("The studio's time zone '{Zone}' is not known on this host", site?.TimeZone);
            throw new StudioException(503, "The studio's time zone could not be determined.");
        }

        _site.Set(zone);
        return zone;
    }

    /// <summary>Walks a paged Mindbody list under a page cap. A result that would be cut short is an error, never a silent partial list.</summary>
    private static async Task<List<T>> WalkAsync<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> fetch, int maxPages = MaxPages)
    {
        var all = new List<T>();
        var offset = 0;
        for (var page = 0; page < maxPages; page++)
        {
            var (items, total) = await fetch(PageSize, offset);
            var count = items?.Count ?? 0;
            if (items is not null)
                all.AddRange(items);
            offset += count;
            if (count < PageSize || (total.HasValue && offset >= total.Value))
                return all;
        }

        throw new StudioException(503, "The studio returned more results than this request can safely cover. Narrow the request.");
    }

    private async Task<List<SessionType>> GetAppointmentSessionTypesAsync(CancellationToken ct)
    {
        var all = await WalkAsync(async (limit, offset) =>
        {
            var r = await _gateway.ReadAsync((c, token) => c.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Authorization,
                RequestOnlineOnly = true,
                RequestLimit = limit,
                RequestOffset = offset
            }, c.Options, token), ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        });
        return all.Where(s => s.Type?.Value == "Appointment").ToList();
    }

    private async Task<SessionType> RequireAppointmentSessionTypeAsync(int id, CancellationToken ct)
    {
        var st = (await GetAppointmentSessionTypesAsync(ct)).FirstOrDefault(s => s.Id == id);
        return st ?? throw new StudioException(404, $"Session type {id} is not a one-to-one session type the studio offers.");
    }

    // ------------------------------------------------------------------ 1. classes

    private static (DateOnly From, DateOnly To) ResolveRange(string? from, string? to, DateOnly today, bool defaultsAllowed)
    {
        DateOnly f, t;
        if (string.IsNullOrWhiteSpace(from))
        {
            if (!defaultsAllowed) throw new StudioException(400, "'from' is required (yyyy-MM-dd).");
            f = today;
        }
        else if (!StudioTime.TryParseDate(from, out f))
            throw new StudioException(400, "'from' is not a valid date (yyyy-MM-dd).");

        if (string.IsNullOrWhiteSpace(to))
        {
            if (!defaultsAllowed) throw new StudioException(400, "'to' is required (yyyy-MM-dd).");
            t = f.AddDays(7);
        }
        else if (!StudioTime.TryParseDate(to, out t))
            throw new StudioException(400, "'to' is not a valid date (yyyy-MM-dd).");

        if (t < f)
            throw new StudioException(400, "'to' must not be before 'from'.");
        if (t.DayNumber - f.DayNumber + 1 > MaxRangeDays)
            throw new StudioException(400, $"The range may cover at most {MaxRangeDays} days.");
        return (f, t);
    }

    /// <summary>Why a class cannot be booked now, or null when it can. Used by the list and by both booking endpoints so they never disagree.</summary>
    private static string? WhyNotBookable(Class c, TimeZoneInfo zone, bool admin, bool clientKnown)
    {
        if (c.IsCanceled == true) return "The class is cancelled.";
        if (c.StartDateTime is not { } start) return "The class has no start time.";
        if (StudioTime.FromWire(start, zone) <= DateTimeOffset.UtcNow) return "The class has already started.";
        if (c.MaxCapacity is > 0 && c.TotalBooked >= c.MaxCapacity) return "The class is full.";
        if (!admin)
        {
            if (c.Active != true) return "The class is not open to shoppers.";
            if (c.WebCapacity is not > 0 || c.WebBooked >= c.WebCapacity) return "The class has no places left for online booking.";
            if (clientKnown && c.IsAvailable == false) return "The class is not available to you.";
        }
        return null;
    }

    private async Task<List<Class>> GetClassesAsync(DateOnly from, DateOnly to, IReadOnlyList<int>? ids, bool schedulingWindow,
        string? clientId, CancellationToken ct) =>
        await WalkAsync(async (limit, offset) =>
        {
            var r = await _gateway.ReadAsync((c, token) => c.Client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Authorization,
                RequestStartDateTime = DateFilter(from),
                RequestEndDateTime = DateFilter(to),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = schedulingWindow,
                RequestClassIds = ids,
                RequestClientId = clientId,
                RequestLimit = limit,
                RequestOffset = offset
            }, c.Options, token), ct);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        });

    public async Task<List<StudioClassDto>> ListClassesAsync(string? from, string? to, string? userName, CancellationToken ct)
    {
        var zone = await GetZoneAsync(ct);
        var (f, t) = ResolveRange(from, to, StudioTime.Today(zone), defaultsAllowed: true);

        string? clientId = null;
        if (userName is not null)
        {
            var sc = await _db.StudioClients.AsNoTracking().FirstOrDefaultAsync(c => c.UserName == userName, ct);
            if (sc is { Status: StudioClient.ACTIVE })
                clientId = sc.MindbodyClientId;
        }

        var classes = await GetClassesAsync(f, t, null, schedulingWindow: true, clientId, ct);
        var result = new List<StudioClassDto>();
        foreach (var c in classes)
        {
            if (WhyNotBookable(c, zone, admin: false, clientKnown: clientId is not null) is not null)
                continue;
            var start = StudioTime.FromWire(c.StartDateTime!.Value, zone);
            var localDate = DateOnly.FromDateTime(start.DateTime);
            if (localDate < f || localDate > t)
                continue;
            result.Add(ToDto(c, start, zone));
        }

        return result.OrderBy(c => c.StartTime).ThenBy(c => c.Id).ToList();
    }

    private static StudioClassDto ToDto(Class c, DateTimeOffset start, TimeZoneInfo zone)
    {
        var end = c.EndDateTime is { } e ? StudioTime.FromWire(e, zone) : start;
        int? left = null;
        if (c.WebCapacity is > 0)
            left = Math.Max(0, (c.WebCapacity ?? 0) - (c.WebBooked ?? 0));
        if (c.MaxCapacity is > 0)
        {
            var overall = Math.Max(0, (c.MaxCapacity ?? 0) - (c.TotalBooked ?? 0));
            left = left is null ? overall : Math.Min(left.Value, overall);
        }
        return new StudioClassDto(c.Id ?? 0, c.ClassDescription?.Name, start, end, c.Location?.Id, c.Location?.Name,
            c.Staff?.DisplayName ?? c.Staff?.Name, left);
    }

    // ------------------------------------------------------------------ 2. session times

    public async Task<List<StudioSlotDto>> ListSlotsAsync(int? sessionTypeId, string? from, string? to, CancellationToken ct)
    {
        if (sessionTypeId is null or <= 0)
            throw new StudioException(400, "'sessionTypeId' is required.");
        var zone = await GetZoneAsync(ct);
        var (f, t) = ResolveRange(from, to, StudioTime.Today(zone), defaultsAllowed: false);

        var st = await RequireAppointmentSessionTypeAsync(sessionTypeId.Value, ct);
        var length = SessionLength(st);
        var times = await GetSlotTimesAsync(st.Id!.Value, ct);

        var now = DateTimeOffset.UtcNow;
        var slots = new List<StudioSlotDto>();
        for (var day = f; day <= t; day = day.AddDays(1))
        {
            foreach (var time in times)
            {
                var wall = day.ToDateTime(TimeOnly.MinValue) + time;
                var start = StudioTime.FromWall(wall, zone);
                if (start <= now)
                    continue;
                var end = StudioTime.FromWall(wall.AddMinutes(length), zone);
                slots.Add(new StudioSlotDto(st.Id!.Value, start, end));
            }
        }
        return slots;
    }

    private static int SessionLength(SessionType st) =>
        st.DefaultTimeLength is > 0 ? st.DefaultTimeLength.Value
            : throw new StudioException(422, "The studio has not set a length for this session type, so its end time is unknown.");

    /// <summary>The times of day a session of this type can start, whether or not a trainer is free then.</summary>
    private async Task<List<TimeSpan>> GetSlotTimesAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await _gateway.ReadAsync((c, token) => c.Client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = c.SiteId,
            Authorization = c.Authorization,
            RequestSessionTypeIds = new[] { sessionTypeId }
        }, c.Options, token), ct);

        var strings = r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                      ?? Array.Empty<string>();
        var times = new List<TimeSpan>();
        foreach (var s in strings)
        {
            if (TimeSpan.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out var ts) && ts >= TimeSpan.Zero && ts < TimeSpan.FromDays(1))
                times.Add(ts);
            else if (DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var dt))
                times.Add(dt.TimeOfDay);
        }
        return times.Distinct().OrderBy(x => x).ToList();
    }

    // ------------------------------------------------------------------ 5. trainers (front desk)

    public async Task<List<StudioTrainerDto>> ListTrainersAsync(CancellationToken ct)
    {
        var staff = await WalkAsync(async (limit, offset) =>
        {
            var r = await _gateway.ReadAsync((c, token) => c.Client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = c.SiteId,
                Authorization = c.Authorization,
                RequestIncludeInactive = true,
                RequestLimit = limit,
                RequestOffset = offset
            }, c.Options, token), ct);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        }, maxPages: 50);

        return staff.Select(s => new StudioTrainerDto(s.Id, s.FirstName, s.LastName, s.Name, s.DisplayName, s.Email,
            s.MobilePhone, s.HomePhone, s.WorkPhone, s.Address, s.City, s.State, s.PostalCode, s.Country, s.Active,
            s.ClassTeacher, s.AppointmentInstructor, s.Bio, s.ImageUrl)).ToList();
    }
}
