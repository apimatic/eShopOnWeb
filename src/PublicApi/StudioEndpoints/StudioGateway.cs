using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>A list read through the provider's pages; <see cref="IsTruncated"/> is true when the page cap stopped the walk.</summary>
public sealed record Walked<T>(IReadOnlyList<T> Items, bool IsTruncated, int? Total);

/// <summary>
/// The only place that calls Mindbody. Every call carries SiteId and the staff token, and is re-sent once with a
/// fresh token when Mindbody rejects the cached one (401), which also covers a token that expired mid-flight.
/// </summary>
public sealed class StudioGateway
{
    public const int PageSize = 100;
    public const int MaxPages = 50;

    private readonly MindbodyPublicApiClient _c;
    private readonly StaffTokenProvider _tokens;
    private readonly string _site;
    private readonly SemaphoreSlim _zoneGate = new(1, 1);
    private volatile ZoneCache? _zone;

    private sealed record ZoneCache(TimeZoneInfo Zone, DateTimeOffset At);

    public StudioGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens, IOptions<MindbodySettings> settings)
    {
        _c = client; _tokens = tokens; _site = settings.Value.SiteId!;
    }

    private async Task<T> Authed<T>(Func<string, Task<T>> call, CancellationToken ct)
    {
        var token = await _tokens.GetAsync(ct);
        try { return await call(token); }
        catch (ApiException ex) when ((int)ex.StatusCode == 401)
        {
            _tokens.Invalidate(token);
            var fresh = await _tokens.GetAsync(ct);
            return await call(fresh);
        }
    }

    private static async Task<Walked<T>> Walk<T>(Func<int, Task<(IReadOnlyList<T>? Items, int? Total)>> page)
    {
        var all = new List<T>();
        int? total = null;
        for (var p = 0; p < MaxPages; p++)
        {
            var (items, t) = await page(p * PageSize);
            total = t ?? total;
            var n = items?.Count ?? 0;
            if (items is not null) all.AddRange(items);
            if (n == 0 || n < PageSize && (total is null || all.Count >= total)) return new(all, false, total ?? all.Count);
            if (total is not null && all.Count >= total) return new(all, false, total);
        }
        return new(all, true, total);
    }

    // ---- site clock ------------------------------------------------------------------------------------------

    /// <summary>The studio's time zone (GetSites); re-read hourly so the process can run for weeks.</summary>
    public async Task<TimeZoneInfo> ZoneAsync(CancellationToken ct)
    {
        var z = _zone;
        if (z is not null && DateTimeOffset.UtcNow - z.At < TimeSpan.FromHours(1)) return z.Zone;
        await _zoneGate.WaitAsync(ct);
        try
        {
            z = _zone;
            if (z is not null && DateTimeOffset.UtcNow - z.At < TimeSpan.FromHours(1)) return z.Zone;
            try
            {
                // GetSites takes no SiteId header, so a site-bound staff token is refused ("token site id does not
                // match"); Mindbody serves it to the API key alone, so the empty Authorization header is removed.
                var r = await _c.SiteApi.GetSites(
                    new GetSitesOperationRequest { RequestSiteIds = new[] { int.Parse(_site) } },
                    new MindbodyPublicApi.Core.RequestOptions
                    { Headers = new[] { new MindbodyPublicApi.Core.Models.HeaderParam("authorization", null) } },
                    ct);
                var id = r.Sites?.FirstOrDefault(x => x.Id == int.Parse(_site))?.TimeZone;
                var zone = FindZone(id) ?? throw new InvalidOperationException("Unknown studio time zone.");
                _zone = new ZoneCache(zone, DateTimeOffset.UtcNow);
                return zone;
            }
            catch when (z is not null)
            {
                return z.Zone; // keep serving with the last known zone
            }
        }
        finally { _zoneGate.Release(); }
    }

    private static TimeZoneInfo? FindZone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException || ex is InvalidTimeZoneException)
        {
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var win)) return TimeZoneInfo.FindSystemTimeZoneById(win);
            if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana)) return TimeZoneInfo.FindSystemTimeZoneById(iana);
            return null;
        }
    }

    // ---- reads -----------------------------------------------------------------------------------------------

    public Task<Walked<Location>> LocationsAsync(CancellationToken ct) =>
        Walk<Location>(async off =>
        {
            var r = await Authed(t => _c.SiteApi.GetLocations(new GetLocationsOperationRequest
            { SiteId = _site, Authorization = t, RequestLimit = PageSize, RequestOffset = off }, cancellationToken: ct), ct);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        });

    public async Task<IReadOnlyList<string>> ReferralTypesAsync(CancellationToken ct)
    {
        var r = await Authed(t => _c.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        { SiteId = _site, Authorization = t }, cancellationToken: ct), ct);
        return r.ReferralTypes ?? new List<string>();
    }

    public Task<Walked<SessionType>> SessionTypesAsync(CancellationToken ct) =>
        Walk<SessionType>(async off =>
        {
            var r = await Authed(t => _c.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            { SiteId = _site, Authorization = t, RequestOnlineOnly = true, RequestLimit = PageSize, RequestOffset = off }, cancellationToken: ct), ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        });

    /// <summary>Classes whose day falls in [from, to] (dates only are compared by Mindbody).</summary>
    public Task<Walked<Class>> ClassesAsync(DateOnly from, DateOnly to, IReadOnlyList<int>? classIds, CancellationToken ct) =>
        Walk<Class>(async off =>
        {
            var r = await Authed(t => _c.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _site, Authorization = t,
                RequestStartDateTime = Midnight(from), RequestEndDateTime = EndOfDay(to),
                RequestHideCanceledClasses = true, RequestSchedulingWindow = true,
                RequestClassIds = classIds, RequestLimit = PageSize, RequestOffset = off,
            }, cancellationToken: ct), ct);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        });

    // Mindbody compares the end as a date-time: midnight would drop the end day itself.
    private static DateTimeOffset EndOfDay(DateOnly d) => new(d.ToDateTime(new TimeOnly(23, 59, 59)), TimeSpan.Zero);

    private static DateTimeOffset Midnight(DateOnly d) => new(d.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    public async Task<ClientWithSuspensionInfo?> ClientByIdAsync(string clientId, CancellationToken ct)
    {
        var r = await Authed(t => _c.ClientApi.GetClients(new GetClientsOperationRequest
        { SiteId = _site, Authorization = t, RequestClientIDs = new[] { clientId }, RequestIncludeInactive = true, RequestLimit = 5 }, cancellationToken: ct), ct);
        return r.Clients?.FirstOrDefault(c => string.Equals(c.Id, clientId, StringComparison.OrdinalIgnoreCase));
    }

    public Task<Walked<VisitWithWaitlistInfo>> ScheduleAsync(string clientId, DateOnly from, DateOnly to, CancellationToken ct) =>
        Walk<VisitWithWaitlistInfo>(async off =>
        {
            var r = await Authed(t => _c.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = _site, Authorization = t, RequestClientId = clientId,
                RequestStartDate = Midnight(from), RequestEndDate = EndOfDay(to),
                RequestLimit = PageSize, RequestOffset = off,
            }, cancellationToken: ct), ct);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        });

    public async Task<IReadOnlyList<string>> SessionGridAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await Authed(t => _c.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        { SiteId = _site, Authorization = t, RequestSessionTypeIds = new[] { sessionTypeId } }, cancellationToken: ct), ct);
        var grid = r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                   ?? r.ActiveSessionTimes;
        return grid ?? new List<string>();
    }

    public Task<Walked<Availability>> BookableAsync(int sessionTypeId, DateOnly day, CancellationToken ct) =>
        Walk<Availability>(async off =>
        {
            var r = await Authed(t => _c.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _site, Authorization = t, RequestSessionTypeIds = new[] { sessionTypeId },
                RequestStartDate = Midnight(day), RequestEndDate = EndOfDay(day),
                RequestLimit = PageSize, RequestOffset = off,
            }, cancellationToken: ct), ct);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        });

    public Task<Walked<Appointment>> AppointmentsAsync(string clientId, DateOnly from, DateOnly to, IReadOnlyList<int>? ids, CancellationToken ct) =>
        Walk<Appointment>(async off =>
        {
            var r = await Authed(t => _c.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _site, Authorization = t, RequestClientId = clientId, RequestAppointmentIds = ids,
                RequestStartDate = Midnight(from), RequestEndDate = EndOfDay(to),
                RequestLimit = PageSize, RequestOffset = off,
            }, cancellationToken: ct), ct);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        });

    public Task<Walked<Staff>> StaffAsync(CancellationToken ct) =>
        Walk<Staff>(async off =>
        {
            var r = await Authed(t => _c.StaffApi.GetStaff(new GetStaffOperationRequest
            { SiteId = _site, Authorization = t, RequestIncludeInactive = true, RequestLimit = PageSize, RequestOffset = off }, cancellationToken: ct), ct);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        });

    // ---- writes ----------------------------------------------------------------------------------------------

    public async Task<Client?> AddClientAsync(AddClientRequest body, CancellationToken ct)
    {
        var r = await Authed(t => _c.ClientApi.AddClient(new AddClientOperationRequest
        { SiteId = _site, Authorization = t, Body = body }, cancellationToken: ct), ct);
        return r.Client;
    }

    public async Task<AddClientToClassVisit?> AddToClassAsync(string clientId, int classId, CancellationToken ct)
    {
        var r = await Authed(t => _c.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
        {
            SiteId = _site, Authorization = t,
            Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId },
        }, cancellationToken: ct), ct);
        return r.Visit;
    }

    public Task RemoveFromClassAsync(string clientId, int classId, int visitId, CancellationToken ct) =>
        Authed(async t =>
        {
            await _c.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
            {
                SiteId = _site, Authorization = t,
                Body = new RemoveClientFromClassRequest { ClientId = clientId, ClassId = classId, VisitId = visitId },
            }, cancellationToken: ct);
            return 0;
        }, ct);

    public async Task<Appointment?> AddAppointmentAsync(AddAppointmentRequest body, CancellationToken ct)
    {
        var r = await Authed(t => _c.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
        { SiteId = _site, Authorization = t, Body = body }, cancellationToken: ct), ct);
        return r.Appointment;
    }

    public Task CancelAppointmentAsync(long appointmentId, CancellationToken ct) =>
        Authed(async t =>
        {
            await _c.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
            {
                SiteId = _site, Authorization = t,
                Body = new UpdateAppointmentRequest { AppointmentId = appointmentId, Execute = "cancel" },
            }, cancellationToken: ct);
            return 0;
        }, ct);
}
