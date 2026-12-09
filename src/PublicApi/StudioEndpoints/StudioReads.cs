using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public record PagedResult<T>(IReadOnlyList<T> Items, int TotalResults, bool Truncated);

/// <summary>Read-only Mindbody lookups. These define the "offered sets" that caller-supplied values are checked against.</summary>
public class StudioReads
{
    public const int PageSize = 100;
    public const int MaxPages = 20;

    private readonly MindbodyGateway _gateway;
    private readonly MindbodySettings _settings;

    public StudioReads(MindbodyGateway gateway, MindbodySettings settings)
    {
        _gateway = gateway;
        _settings = settings;
    }

    private string Site => _settings.SiteId;

    /// <summary>Classes in [from, to] (studio days). The truncated flag says the page cap cut the walk short.</summary>
    public async Task<PagedResult<Class>> GetClassesAsync(
        DateOnly from, DateOnly to, TimeZoneInfo zone, string? viewingClientId, IReadOnlyList<int>? classIds, bool shopperView, CancellationToken ct)
    {
        var all = new List<Class>();
        var total = 0;
        var truncated = false;
        for (var page = 0; ; page++)
        {
            if (page >= MaxPages) { truncated = true; break; }
            var offset = page * PageSize;
            var response = await _gateway.CallAsync((c, token, opts) => c.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                RequestStartDateTime = SiteClock.StartOfDay(from, zone),
                RequestEndDateTime = SiteClock.StartOfDay(to, zone),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = shopperView ? true : null,
                RequestClientId = viewingClientId,
                RequestClassIds = classIds,
                RequestLimit = PageSize,
                RequestOffset = offset,
            }, opts, ct), ct, write: false);
            var items = response.Classes ?? [];
            all.AddRange(items);
            total = response.PaginationResponse?.TotalResults ?? all.Count;
            if (items.Count == 0 || offset + items.Count >= total) break;
        }
        return new PagedResult<Class>(all, total, truncated);
    }

    public async Task<IReadOnlyList<Location>> GetLocationsAsync(CancellationToken ct)
    {
        var all = new List<Location>();
        for (var page = 0; ; page++)
        {
            if (page >= MaxPages) throw StudioException.Unavailable("The studio location list is too long to check right now.");
            var offset = page * PageSize;
            var r = await _gateway.CallAsync((c, token, opts) => c.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = Site, Authorization = token, RequestLimit = PageSize, RequestOffset = offset,
            }, opts, ct), ct, write: false);
            var items = r.Locations ?? [];
            all.AddRange(items);
            var total = r.PaginationResponse?.TotalResults ?? all.Count;
            if (items.Count == 0 || offset + items.Count >= total) break;
        }
        return all;
    }

    public async Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct)
    {
        var r = await _gateway.CallAsync((c, token, opts) => c.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        {
            SiteId = Site, Authorization = token,
        }, opts, ct), ct, write: false);
        return r.ReferralTypes ?? [];
    }

    public async Task<IReadOnlyList<string>> GetRequiredClientFieldsAsync(CancellationToken ct)
    {
        var r = await _gateway.CallAsync((c, token, opts) => c.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
        {
            SiteId = Site, Authorization = token,
        }, opts, ct), ct, write: false);
        return r.RequiredClientFields ?? [];
    }

    public async Task<bool> HasRequiredClientIndexesAsync(CancellationToken ct)
    {
        var r = await _gateway.CallAsync((c, token, opts) => c.ClientApi.GetClientIndexes(new GetClientIndexesOperationRequest
        {
            SiteId = Site, Authorization = token, RequestRequiredOnly = true,
        }, opts, ct), ct, write: false);
        return r.ClientIndexes?.Any(i => i.RequiredBusinessMode == true) == true; // clients are added in business (staff) mode
    }

    /// <summary>Session types the studio offers online as one-to-one sessions (with a known length).</summary>
    public async Task<IReadOnlyList<SessionType>> GetAppointmentSessionTypesAsync(CancellationToken ct)
    {
        var all = new List<SessionType>();
        for (var page = 0; ; page++)
        {
            if (page >= MaxPages) throw StudioException.Unavailable("The studio session type list is too long to check right now.");
            var offset = page * PageSize;
            var r = await _gateway.CallAsync((c, token, opts) => c.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = Site, Authorization = token, RequestOnlineOnly = true, RequestLimit = PageSize, RequestOffset = offset,
            }, opts, ct), ct, write: false);
            var items = r.SessionTypes ?? [];
            all.AddRange(items);
            var total = r.PaginationResponse?.TotalResults ?? all.Count;
            if (items.Count == 0 || offset + items.Count >= total) break;
        }
        return all.Where(s => s.Type is { } t && t.Is("Appointment") && s.Id != null).ToList();
    }

    public async Task<SessionType> RequireAppointmentSessionTypeAsync(int sessionTypeId, CancellationToken ct)
    {
        var types = await GetAppointmentSessionTypesAsync(ct);
        var st = types.FirstOrDefault(s => s.Id == sessionTypeId)
            ?? throw StudioException.NotFound($"Session type {sessionTypeId} is not one of the studio's one-to-one sessions.");
        if (st.DefaultTimeLength is not > 0)
            throw StudioException.Unprocessable($"Session type {sessionTypeId} cannot be offered online (it has no standard length).");
        return st;
    }

    /// <summary>The time-of-day grid a session type can start on (not availability), complete (not paged).</summary>
    public async Task<IReadOnlyList<TimeSpan>> GetSessionStartTimesAsync(int sessionTypeId, CancellationToken ct)
    {
        var all = new HashSet<TimeSpan>();
        var r = await _gateway.CallAsync((c, token, opts) => c.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = Site, Authorization = token, RequestSessionTypeIds = [sessionTypeId],
        }, opts, ct), ct, write: false);
        foreach (var entry in r.SessionTypeActiveSessionTimes ?? [])
        {
            if (entry.SessionTypeId != sessionTypeId) continue;
            foreach (var s in entry.ActiveSessionTimes ?? [])
                if (TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var t)) all.Add(t);
        }
        return all.OrderBy(t => t).ToList();
    }

    public async Task<IReadOnlyList<Availability>> GetBookableItemsAsync(int sessionTypeId, int locationId, DateOnly day, TimeZoneInfo zone, CancellationToken ct)
    {
        var all = new List<Availability>();
        for (var page = 0; ; page++)
        {
            if (page >= MaxPages) break;
            var offset = page * PageSize;
            var r = await _gateway.CallAsync((c, token, opts) => c.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = Site, Authorization = token,
                RequestSessionTypeIds = [sessionTypeId],
                RequestLocationIds = [locationId],
                RequestStartDate = SiteClock.StartOfDay(day, zone),
                RequestEndDate = SiteClock.StartOfDay(day, zone),
                RequestLimit = PageSize, RequestOffset = offset,
            }, opts, ct), ct, write: false);
            var items = r.Availabilities ?? [];
            all.AddRange(items);
            var total = r.PaginationResponse?.TotalResults ?? all.Count;
            if (items.Count == 0 || offset + items.Count >= total) break;
        }
        return all;
    }

    public async Task<ClientWithSuspensionInfo?> FindClientByIdAsync(string clientId, CancellationToken ct)
    {
        var r = await _gateway.CallAsync((c, token, opts) => c.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = Site, Authorization = token, RequestClientIDs = [clientId], RequestIncludeInactive = true,
        }, opts, ct), ct, write: false);
        return r.Clients?.FirstOrDefault(x => string.Equals(x.Id, clientId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The client's visits around a class (settle read for class bookings and cancellations).</summary>
    public async Task<IReadOnlyList<Visit>> GetVisitsAsync(string clientId, DateTimeOffset aroundStartUtc, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(aroundStartUtc, zone).DateTime);
        var all = new List<Visit>();
        for (var page = 0; ; page++)
        {
            if (page >= MaxPages) throw StudioException.Unavailable("The studio visit list is too long to check right now.");
            var offset = page * PageSize;
            var r = await _gateway.CallAsync((c, token, opts) => c.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = Site, Authorization = token, RequestClientId = clientId,
                RequestStartDate = SiteClock.StartOfDay(day.AddDays(-1), zone),
                RequestEndDate = SiteClock.StartOfDay(day.AddDays(1), zone),
                RequestLimit = PageSize, RequestOffset = offset,
            }, opts, ct), ct, write: false);
            var items = r.Visits ?? [];
            all.AddRange(items);
            var total = r.PaginationResponse?.TotalResults ?? all.Count;
            if (items.Count == 0 || offset + items.Count >= total) break;
        }
        return all;
    }

    public static bool IsCancelledVisit(Visit v) =>
        v.LateCancelled == true || (v.AppointmentStatus is { } s && (s.Is("Cancelled") || s.Is("LateCancelled")));

    public async Task<IReadOnlyList<Appointment>> GetAppointmentsAsync(string clientId, DateTimeOffset aroundStartUtc, TimeZoneInfo zone, CancellationToken ct)
    {
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(aroundStartUtc, zone).DateTime);
        var all = new List<Appointment>();
        for (var page = 0; ; page++)
        {
            if (page >= MaxPages) throw StudioException.Unavailable("The studio appointment list is too long to check right now.");
            var offset = page * PageSize;
            var r = await _gateway.CallAsync((c, token, opts) => c.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = Site, Authorization = token, RequestClientId = clientId,
                RequestStartDate = SiteClock.StartOfDay(day, zone),
                RequestEndDate = SiteClock.StartOfDay(day, zone),
                RequestLimit = PageSize, RequestOffset = offset,
            }, opts, ct), ct, write: false);
            var items = r.Appointments ?? [];
            all.AddRange(items);
            var total = r.PaginationResponse?.TotalResults ?? all.Count;
            if (items.Count == 0 || offset + items.Count >= total) break;
        }
        return all;
    }

    public static bool IsCancelledAppointment(Appointment a) =>
        a.Status is { } s && (s.Is("Cancelled") || s.Is("LateCancelled"));
}
