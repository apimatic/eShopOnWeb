using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The only place that calls the Mindbody SDK. Every call carries the staff user token and the configured
/// site; every read that can run to several pages walks them all, up to <see cref="MaxPages"/>.
/// SDK exceptions are not translated here: the callers' convergence needs to see them.
/// </summary>
public sealed class MindbodyGateway
{
    public const int MaxPages = 50;
    private const int PageSize = 100;

    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenProvider _tokens;
    private readonly IOptionsMonitor<MindbodySettings> _settings;

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens, IOptionsMonitor<MindbodySettings> settings)
    {
        _client = client;
        _tokens = tokens;
        _settings = settings;
    }

    private string Site => _settings.CurrentValue.SiteId!;

    /// <summary>Runs a call with the staff token; a 401 means the token was not accepted, so a fresh one is minted and the call sent once more.</summary>
    private async Task<T> Authed<T>(Func<string, Task<T>> call, CancellationToken ct)
    {
        var token = await _tokens.GetAsync(ct);
        try
        {
            return await call(token);
        }
        catch (ApiException ex) when ((int)ex.StatusCode == 401)
        {
            _tokens.Invalidate(token);
            token = await _tokens.GetAsync(ct);
            return await call(token);
        }
    }

    private static async Task<(List<T> Items, bool Truncated)> Pages<T>(
        Func<int, Task<(IReadOnlyList<T>? Items, PaginationResponse? Page)>> read)
    {
        var all = new List<T>();
        for (var page = 0; page < MaxPages; page++)
        {
            var offset = page * PageSize;
            var (items, p) = await read(offset);
            var count = items?.Count ?? 0;
            if (items is not null)
            {
                all.AddRange(items);
            }
            var total = p?.TotalResults;
            if (count == 0 || (total.HasValue ? offset + count >= total.Value : count < PageSize))
            {
                return (all, false);
            }
        }
        return (all, true);
    }

    // ---- site -------------------------------------------------------------------------------------

    public Task<string?> GetSiteTimeZoneAsync(CancellationToken ct) => Authed(async token =>
    {
        var response = await _client.SiteApi.GetSites(
            new GetSitesOperationRequest { Authorization = token, RequestSiteIds = [int.Parse(Site, CultureInfo.InvariantCulture)] },
            new RequestOptions { Headers = [new HeaderParam("siteId", Site)] },
            ct);
        return response.Sites?.FirstOrDefault()?.TimeZone;
    }, ct);

    public Task<(List<Location> Items, bool Truncated)> GetLocationsAsync(CancellationToken ct) => Authed(token => Pages(async offset =>
    {
        var r = await _client.SiteApi.GetLocations(new GetLocationsOperationRequest
        { SiteId = Site, Authorization = token, RequestLimit = PageSize, RequestOffset = offset }, cancellationToken: ct);
        return (r.Locations, r.PaginationResponse);
    }), ct);

    /// <summary>Online-bookable session types.</summary>
    public Task<(List<SessionType> Items, bool Truncated)> GetSessionTypesAsync(CancellationToken ct) => Authed(token => Pages(async offset =>
    {
        var r = await _client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
        { SiteId = Site, Authorization = token, RequestOnlineOnly = true, RequestLimit = PageSize, RequestOffset = offset }, cancellationToken: ct);
        return (r.SessionTypes, r.PaginationResponse);
    }), ct);

    // ---- classes ----------------------------------------------------------------------------------

    /// <summary>Classes whose date lies in the range (dates are studio calendar dates).</summary>
    public Task<(List<Class> Items, bool Truncated)> GetClassesAsync(DateOnly from, DateOnly to, SiteZone zone, CancellationToken ct) => Authed(token => Pages(async offset =>
    {
        // Mindbody compares the date only, so midday keeps the written UTC date the intended one.
        var r = await _client.ClassApi.GetClasses(new GetClassesOperationRequest
        {
            SiteId = Site,
            Authorization = token,
            RequestStartDateTime = zone.DayInstant(from),
            RequestEndDateTime = zone.DayInstant(to),
            RequestHideCanceledClasses = true,
            RequestSchedulingWindow = true,
            RequestLimit = PageSize,
            RequestOffset = offset
        }, cancellationToken: ct);
        return (r.Classes, r.PaginationResponse);
    }), ct);

    /// <summary>
    /// One class of the timetable by id (cancelled, hidden and started ones included); null when the studio has no such class.
    /// Classes are looked up through the class list: the studio's class-visits answer carries a
    /// zero last-modified date the SDK cannot read.
    /// </summary>
    public Task<Class?> GetClassByIdAsync(int classId, SiteZone zone, CancellationToken ct) => Authed(async token =>
    {
        var r = await _client.ClassApi.GetClasses(new GetClassesOperationRequest
        {
            SiteId = Site,
            Authorization = token,
            RequestClassIds = [classId],
            RequestStartDateTime = zone.DayInstant(zone.Today.AddDays(-60)),
            RequestEndDateTime = zone.DayInstant(zone.Today.AddDays(400)),
            RequestHideCanceledClasses = false
        }, cancellationToken: ct);
        return r.Classes?.FirstOrDefault(c => c.Id == classId);
    }, ct);

    /// <summary>The visits (places in classes) of a client on a studio calendar day.</summary>
    public Task<(List<Visit> Items, bool Truncated)> GetClientVisitsAsync(string clientId, DateOnly day, SiteZone zone, CancellationToken ct) => Authed(token => Pages(async offset =>
    {
        var r = await _client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
        {
            SiteId = Site,
            Authorization = token,
            RequestClientId = clientId,
            RequestStartDate = zone.DayInstant(day),
            RequestEndDate = zone.DayInstant(day),
            RequestLimit = PageSize,
            RequestOffset = offset
        }, cancellationToken: ct);
        return (r.Visits, r.PaginationResponse);
    }), ct);

    public Task<AddClientToClassVisit?> AddClientToClassAsync(string clientId, int classId, CancellationToken ct) => Authed(async token =>
    {
        var r = await _client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
        {
            SiteId = Site,
            Authorization = token,
            Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, RequirePayment = false, SendEmail = false }
        }, cancellationToken: ct);
        return r.Visit;
    }, ct);

    public Task RemoveClientFromClassAsync(string clientId, int classId, CancellationToken ct) => Authed(async token =>
    {
        await _client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
        {
            SiteId = Site,
            Authorization = token,
            Body = new RemoveClientFromClassRequest { ClientId = clientId, ClassId = classId, SendEmail = false }
        }, cancellationToken: ct);
        return true;
    }, ct);

    // ---- appointments -----------------------------------------------------------------------------

    /// <summary>The business-hours grid of start times (time-of-day strings) of one session type.</summary>
    public Task<IReadOnlyList<string>> GetSessionTimesAsync(int sessionTypeId, CancellationToken ct) => Authed<IReadOnlyList<string>>(async token =>
    {
        var r = await _client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        { SiteId = Site, Authorization = token, RequestSessionTypeIds = [sessionTypeId] }, cancellationToken: ct);
        var mine = r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes;
        return mine ?? (IReadOnlyList<string>)(r.ActiveSessionTimes ?? []);
    }, ct);

    public Task<(List<Availability> Items, bool Truncated)> GetBookableAsync(int sessionTypeId, DateOnly day, int locationId, SiteZone zone, CancellationToken ct) => Authed(token => Pages(async offset =>
    {
        var r = await _client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
        {
            SiteId = Site,
            Authorization = token,
            RequestSessionTypeIds = [sessionTypeId],
            RequestLocationIds = [locationId],
            RequestStartDate = zone.DayInstant(day),
            RequestEndDate = zone.DayInstant(day),
            RequestLimit = PageSize,
            RequestOffset = offset
        }, cancellationToken: ct);
        return (r.Availabilities, r.PaginationResponse);
    }), ct);

    public Task<(List<Appointment> Items, bool Truncated)> GetAppointmentsAsync(
        string? clientId, IReadOnlyList<int>? ids, DateOnly from, DateOnly to, SiteZone zone, CancellationToken ct) => Authed(token => Pages(async offset =>
    {
        var r = await _client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
        {
            SiteId = Site,
            Authorization = token,
            RequestClientId = clientId,
            RequestAppointmentIds = ids,
            RequestStartDate = zone.DayInstant(from),
            RequestEndDate = zone.DayInstant(to),
            RequestLimit = PageSize,
            RequestOffset = offset
        }, cancellationToken: ct);
        return (r.Appointments, r.PaginationResponse);
    }), ct);

    public Task<Appointment?> AddAppointmentAsync(string clientId, int locationId, int sessionTypeId, long? staffId, DateTime wallStart, CancellationToken ct) => Authed(async token =>
    {
        var r = await _client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
        {
            SiteId = Site,
            Authorization = token,
            Body = new AddAppointmentRequest
            {
                ClientId = clientId,
                LocationId = locationId,
                SessionTypeId = sessionTypeId,
                StaffId = staffId,
                StartDateTime = SiteZone.ForApi(wallStart),
                ApplyPayment = false,
                SendEmail = false
            }
        }, cancellationToken: ct);
        return r.Appointment;
    }, ct);

    public Task CancelAppointmentAsync(long appointmentId, CancellationToken ct) => Authed(async token =>
    {
        await _client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
        {
            SiteId = Site,
            Authorization = token,
            Body = new UpdateAppointmentRequest { AppointmentId = appointmentId, Execute = "cancel", SendEmail = false }
        }, cancellationToken: ct);
        return true;
    }, ct);

    // ---- clients ----------------------------------------------------------------------------------

    /// <summary>The studio clients whose email is exactly <paramref name="email"/> (case-insensitive).</summary>
    public async Task<(List<ClientWithSuspensionInfo> Items, bool Truncated)> FindClientsByEmailAsync(string email, CancellationToken ct)
    {
        var (items, truncated) = await Authed(token => Pages(async offset =>
        {
            var r = await _client.ClientApi.GetClients(new GetClientsOperationRequest
            { SiteId = Site, Authorization = token, RequestSearchText = email, RequestIncludeInactive = true, RequestLimit = PageSize, RequestOffset = offset }, cancellationToken: ct);
            return (r.Clients, r.PaginationResponse);
        }), ct);
        return (items.Where(c => string.Equals(c.Email?.Trim(), email, StringComparison.OrdinalIgnoreCase)).ToList(), truncated);
    }

    public Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct) => Authed<IReadOnlyList<string>>(async token =>
    {
        var r = await _client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        { SiteId = Site, Authorization = token }, cancellationToken: ct);
        return r.ReferralTypes ?? [];
    }, ct);

    public Task<string?> AddClientAsync(AddClientRequest body, CancellationToken ct) => Authed(async token =>
    {
        var r = await _client.ClientApi.AddClient(new AddClientOperationRequest
        { SiteId = Site, Authorization = token, Body = body }, cancellationToken: ct);
        return r.Client?.Id;
    }, ct);

    // ---- staff ------------------------------------------------------------------------------------

    public Task<(List<Staff> Items, bool Truncated)> GetStaffAsync(CancellationToken ct) => Authed(token => Pages(async offset =>
    {
        var r = await _client.StaffApi.GetStaff(new GetStaffOperationRequest
        { SiteId = Site, Authorization = token, RequestIncludeInactive = true, RequestLimit = PageSize, RequestOffset = offset }, cancellationToken: ct);
        return (r.StaffMembers, r.PaginationResponse);
    }), ct);
}
