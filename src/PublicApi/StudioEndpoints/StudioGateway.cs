using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The one place that calls the Mindbody SDK. Every call carries the configured site id and the staff token; a
/// token the provider refuses (401) is dropped and the call repeated once. Writes never use the SDK's own retries:
/// the callers settle repeats through <see cref="Converge"/>. SDK exceptions are not translated here.
/// </summary>
public sealed class StudioGateway
{
    public const int PageSize = 100;
    public const int MaxPages = 200;

    private static readonly RequestOptions WriteOptions = new() { MaxRetries = 0 };

    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenProvider _tokens;
    private readonly string _siteId;

    public StudioGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens, MindbodySettings settings)
    {
        _client = client;
        _tokens = tokens;
        _siteId = settings.SiteId;
    }

    private async Task<T> Authed<T>(Func<string, Task<T>> call, CancellationToken ct)
    {
        var token = await _tokens.GetAsync(ct).ConfigureAwait(false);
        try
        {
            return await call(token).ConfigureAwait(false);
        }
        catch (ApiException ex) when ((int)ex.StatusCode == 401)
        {
            _tokens.Invalidate(token);
            token = await _tokens.GetAsync(ct).ConfigureAwait(false);
            return await call(token).ConfigureAwait(false);
        }
    }

    /// <summary>Walks a list by Limit/Offset. A walk that is cut short throws instead of returning a partial list.</summary>
    private static async Task<List<T>> Paged<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, PaginationResponse? Page)>> fetch, CancellationToken ct)
    {
        var all = new List<T>();
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            ct.ThrowIfCancellationRequested();
            var (items, pagination) = await fetch(PageSize, offset).ConfigureAwait(false);
            var count = items?.Count ?? 0;
            if (count > 0)
            {
                all.AddRange(items!);
            }

            offset += count;
            if (count == 0 || (pagination?.TotalResults is { } total && offset >= total))
            {
                return all;
            }
        }

        throw StudioException.Upstream("studio_result_incomplete",
            "The studio list is too long to read in full; try again later.");
    }

    // ---- site facts -------------------------------------------------------------------------------------------

    public async Task<string?> GetSiteTimeZoneName(CancellationToken ct)
    {
        var r = await Authed(t => _client.SiteApi.GetSites(new GetSitesOperationRequest
        {
            Authorization = t,
            RequestSiteIds = new[] { int.Parse(_siteId, System.Globalization.CultureInfo.InvariantCulture) },
            RequestLimit = 1,
        }, new RequestOptions { Headers = new[] { new HeaderParam("SiteId", _siteId) } }, ct), ct).ConfigureAwait(false);
        return r.Sites?.FirstOrDefault()?.TimeZone;
    }

    public Task<List<Location>> GetLocations(CancellationToken ct) =>
        Paged<Location>(async (limit, offset) =>
        {
            var r = await Authed(t => _client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _siteId, Authorization = t, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct), ct).ConfigureAwait(false);
            return (r.Locations, r.PaginationResponse);
        }, ct);

    public Task<List<SessionType>> GetSessionTypes(CancellationToken ct) =>
        Paged<SessionType>(async (limit, offset) =>
        {
            var r = await Authed(t => _client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _siteId, Authorization = t, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct), ct).ConfigureAwait(false);
            return (r.SessionTypes, r.PaginationResponse);
        }, ct);

    public async Task<IReadOnlyList<string>> GetReferralTypes(CancellationToken ct)
    {
        var r = await Authed(t => _client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        {
            SiteId = _siteId, Authorization = t,
        }, cancellationToken: ct), ct).ConfigureAwait(false);
        return r.ReferralTypes ?? new List<string>();
    }

    public async Task<IReadOnlyList<string>> GetRequiredClientFields(CancellationToken ct)
    {
        var r = await Authed(t => _client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
        {
            SiteId = _siteId, Authorization = t,
        }, cancellationToken: ct), ct).ConfigureAwait(false);
        return r.RequiredClientFields ?? new List<string>();
    }

    // ---- clients ----------------------------------------------------------------------------------------------

    public async Task<ClientWithSuspensionInfo?> FindClient(string clientId, CancellationToken ct)
    {
        var r = await Authed(t => _client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = _siteId,
            Authorization = t,
            RequestClientIDs = new[] { clientId },
            RequestIncludeInactive = true,
            RequestLimit = 10,
        }, cancellationToken: ct), ct).ConfigureAwait(false);
        return r.Clients?.FirstOrDefault(c => string.Equals(c.Id, clientId, StringComparison.Ordinal));
    }

    public async Task<AddClientResponse> AddClient(AddClientRequest body, CancellationToken ct) =>
        await Authed(t => _client.ClientApi.AddClient(new AddClientOperationRequest
        {
            SiteId = _siteId, Authorization = t, Body = body,
        }, WriteOptions, ct), ct).ConfigureAwait(false);

    // ---- classes ----------------------------------------------------------------------------------------------

    public Task<List<Class>> GetClasses(DateTimeOffset startDate, DateTimeOffset endDate, string? clientId,
        IReadOnlyList<int>? classIds, bool schedulingWindow, CancellationToken ct) =>
        Paged<Class>(async (limit, offset) =>
        {
            var r = await Authed(t => _client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _siteId,
                Authorization = t,
                RequestStartDateTime = startDate,
                RequestEndDateTime = endDate,
                RequestClientId = clientId,
                RequestClassIds = classIds,
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = schedulingWindow,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct).ConfigureAwait(false);
            return (r.Classes, r.PaginationResponse);
        }, ct);

    public async Task<IReadOnlyList<Visit>> GetClassVisits(int classId, CancellationToken ct)
    {
        var r = await Authed(t => _client.ClassApi.GetClassVisits(new GetClassVisitsOperationRequest
        {
            SiteId = _siteId, Authorization = t, RequestClassId = classId,
        }, cancellationToken: ct), ct).ConfigureAwait(false);
        return r.Class?.Visits ?? new List<Visit>();
    }

    public async Task<AddClientToClassVisit?> AddClientToClass(string clientId, int classId, CancellationToken ct)
    {
        var r = await Authed(t => _client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
        {
            SiteId = _siteId,
            Authorization = t,
            Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, SendEmail = false },
        }, WriteOptions, ct), ct).ConfigureAwait(false);
        return r.Visit;
    }

    public async Task RemoveClientFromClass(string clientId, int classId, int? visitId, CancellationToken ct)
    {
        await Authed(t => _client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
        {
            SiteId = _siteId,
            Authorization = t,
            Body = new RemoveClientFromClassRequest
            {
                ClientId = clientId, ClassId = classId, VisitId = visitId, SendEmail = false,
            },
        }, WriteOptions, ct), ct).ConfigureAwait(false);
    }

    public Task<List<Visit>> GetClientVisits(string clientId, DateTimeOffset start, DateTimeOffset end, CancellationToken ct) =>
        Paged<Visit>(async (limit, offset) =>
        {
            var r = await Authed(t => _client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = _siteId,
                Authorization = t,
                RequestClientId = clientId,
                RequestStartDate = start,
                RequestEndDate = end,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct).ConfigureAwait(false);
            return (r.Visits, r.PaginationResponse);
        }, ct);

    // ---- appointments -----------------------------------------------------------------------------------------

    public async Task<GetActiveSessionTimesResponse> GetActiveSessionTimes(int sessionTypeId, CancellationToken ct) =>
        await Authed(t => _client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = _siteId, Authorization = t, RequestSessionTypeIds = new[] { sessionTypeId }, RequestLimit = 1,
        }, cancellationToken: ct), ct).ConfigureAwait(false);

    public Task<List<Availability>> GetBookableItems(int sessionTypeId, DateTimeOffset startDate, DateTimeOffset endDate,
        IReadOnlyList<int>? locationIds, bool resources, CancellationToken ct) =>
        Paged<Availability>(async (limit, offset) =>
        {
            var r = await Authed(t => _client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _siteId,
                Authorization = t,
                RequestSessionTypeIds = new[] { sessionTypeId },
                RequestStartDate = startDate,
                RequestEndDate = endDate,
                RequestLocationIds = locationIds,
                RequestIncludeResourceAvailability = resources ? true : null,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct).ConfigureAwait(false);
            return (r.Availabilities, r.PaginationResponse);
        }, ct);

    public Task<List<Appointment>> GetStaffAppointments(string clientId, DateTimeOffset start, DateTimeOffset end,
        IReadOnlyList<int>? appointmentIds, CancellationToken ct) =>
        Paged<Appointment>(async (limit, offset) =>
        {
            var r = await Authed(t => _client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _siteId,
                Authorization = t,
                RequestClientId = clientId,
                RequestStartDate = start,
                RequestEndDate = end,
                RequestAppointmentIds = appointmentIds,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct), ct).ConfigureAwait(false);
            return (r.Appointments, r.PaginationResponse);
        }, ct);

    public async Task<Appointment?> AddAppointment(AddAppointmentRequest body, CancellationToken ct)
    {
        var r = await Authed(t => _client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
        {
            SiteId = _siteId, Authorization = t, Body = body,
        }, WriteOptions, ct), ct).ConfigureAwait(false);
        return r.Appointment;
    }

    public async Task CancelAppointment(long appointmentId, CancellationToken ct)
    {
        await Authed(t => _client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
        {
            SiteId = _siteId,
            Authorization = t,
            Body = new UpdateAppointmentRequest { AppointmentId = appointmentId, Execute = "cancel", SendEmail = false },
        }, WriteOptions, ct), ct).ConfigureAwait(false);
    }

    // ---- staff ------------------------------------------------------------------------------------------------

    public Task<List<Staff>> GetStaff(CancellationToken ct) =>
        Paged<Staff>(async (limit, offset) =>
        {
            var r = await Authed(t => _client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _siteId, Authorization = t, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct), ct).ConfigureAwait(false);
            return (r.StaffMembers, r.PaginationResponse);
        }, ct);
}
