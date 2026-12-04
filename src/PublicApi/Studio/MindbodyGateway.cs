using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The only place that calls the Mindbody SDK: sets the site and the staff token on every call, walks every page
/// of a list, and turns every SDK failure into a <see cref="StudioException"/>.
/// </summary>
public sealed class MindbodyGateway
{
    private const int PageSize = 100;
    private const int MaxPages = 200;
    private static readonly TimeSpan RefDataTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ClockTtl = TimeSpan.FromHours(6);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly StaffTokenProvider _tokens;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, MindbodySettings settings, StaffTokenProvider tokens,
        IMemoryCache cache, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _settings = settings;
        _tokens = tokens;
        _cache = cache;
        _logger = logger;
    }

    // ---------------------------------------------------------------- plumbing

    /// <summary>Runs one SDK call with the staff token; renews the token once when Mindbody refuses it.</summary>
    private async Task<T> CallAsync<T>(Func<string, Task<T>> call, bool write, CancellationToken ct)
    {
        var token = await _tokens.GetAsync(ct);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await call(token);
            }
            catch (ApiException<RawError> ex) when (attempt == 0 &&
                (ex.StatusCode == HttpStatusCode.Unauthorized || ex.StatusCode == HttpStatusCode.Forbidden))
            {
                // A refused authorization never acted, so repeating the call with a fresh token is safe.
                token = await _tokens.GetAsync(ct, rejected: token);
            }
            catch (SdkException ex)
            {
                throw Translate(ex, write);
            }
        }
    }

    private StudioException Translate(SdkException ex, bool write)
    {
        switch (ex)
        {
            case ApiException<RawError> api:
            {
                var status = (int)api.StatusCode;
                var (code, message) = ReadError(api.Error);
                _logger.LogWarning("Mindbody refused a call: HTTP {Status} code {Code}", status, code);
                if (status >= 500)
                    return new StudioException(502, "The studio service is unavailable.", ex) { UnknownOutcome = write };
                if (status is 401 or 403)
                    return new StudioException(502, "The studio service refused the app's credentials.", ex);
                if (status == 429)
                    return new StudioException(503, "The studio service is busy; try again shortly.", ex);
                var mapped = status is 404 or 409 or 422 ? status : 400;
                return new StudioException(mapped, message ?? "The studio refused the request.", ex);
            }
            case ResponseDeserializationException de:
            {
                _logger.LogError("Mindbody answered with a body that could not be read: HTTP {Status}", (int)de.StatusCode);
                var unknown = write && ((int)de.StatusCode is >= 200 and < 300 || (int)de.StatusCode >= 500);
                return new StudioException(502, "The studio service returned a response that could not be processed.", ex)
                    { UnknownOutcome = unknown };
            }
            case SdkTimeoutException:
                return new StudioException(504, "The studio service did not answer in time.", ex) { UnknownOutcome = write };
            case SdkConnectionException:
                return new StudioException(502, "The studio service is unreachable.", ex) { UnknownOutcome = write };
            default:
                _logger.LogError(ex, "Studio call failed");
                return new StudioException(502, "The studio service is unavailable.", ex);
        }
    }

    private static (string? Code, string? Message) ReadError(RawError raw)
    {
        try
        {
            var body = raw.ReadAsJson<ApiErrorResponseModel>();
            return (body?.Error?.Code, body?.Error?.Message);
        }
        catch (Exception)
        {
            return (null, null);
        }
    }

    /// <summary>Walks every page; a walk that cannot finish fails instead of returning a short list.</summary>
    private static async Task<List<T>> WalkAsync<T>(
        Func<int, int, CancellationToken, Task<(IReadOnlyList<T>? Items, int? Total)>> page, CancellationToken ct)
    {
        var all = new List<T>();
        var offset = 0;
        for (var pages = 0; pages < MaxPages; pages++)
        {
            var (items, total) = await page(offset, PageSize, ct);
            var count = items?.Count ?? 0;
            if (items is not null) all.AddRange(items);
            offset += count;
            if (count == 0) return all;
            if (total is not null ? offset >= total : count < PageSize) return all;
        }

        throw new StudioException(502, "The studio list is too long to read in full.");
    }

    // ---------------------------------------------------------------- reference data

    public async Task<StudioClock> GetClockAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("mb:clock", out StudioClock? clock) && clock is not null) return clock;
        if (!int.TryParse(_settings.SiteId, out var siteId))
            throw new StudioException(503, "The studio site is not configured correctly.");

        // GetSites sends no SiteId header, so a staff token (which belongs to one site) is refused here: go without it.
        var sites = await CallAsync(_ => _client.SiteApi.GetSites(
            new GetSitesOperationRequest { RequestSiteIds = [siteId] },
            new RequestOptions { Headers = [new HeaderParam("authorization", null)] }, ct), false, ct);
        var zone = sites.Sites?.FirstOrDefault(s => s.Id == siteId)?.TimeZone;
        if (string.IsNullOrWhiteSpace(zone))
            throw new StudioException(503, "The studio time zone is unavailable.");
        clock = new StudioClock(zone);
        _cache.Set("mb:clock", clock, ClockTtl);
        return clock;
    }

    public async Task<IReadOnlyList<Location>> GetLocationsAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("mb:locations", out IReadOnlyList<Location>? cached) && cached is not null) return cached;
        var list = await WalkAsync<Location>(async (offset, limit, c) =>
        {
            var r = await CallAsync(token => _client.SiteApi.GetLocations(new GetLocationsOperationRequest
                { SiteId = _settings.SiteId, Authorization = token, RequestLimit = limit, RequestOffset = offset }, null, c), false, c);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        }, ct);
        _cache.Set("mb:locations", (IReadOnlyList<Location>)list, RefDataTtl);
        return list;
    }

    public async Task<IReadOnlyList<SessionType>> GetSessionTypesAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("mb:sessiontypes", out IReadOnlyList<SessionType>? cached) && cached is not null) return cached;
        var list = await WalkAsync<SessionType>(async (offset, limit, c) =>
        {
            var r = await CallAsync(token => _client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
                { SiteId = _settings.SiteId, Authorization = token, RequestLimit = limit, RequestOffset = offset }, null, c), false, c);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, ct);
        _cache.Set("mb:sessiontypes", (IReadOnlyList<SessionType>)list, RefDataTtl);
        return list;
    }

    public async Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("mb:referrals", out IReadOnlyList<string>? cached) && cached is not null) return cached;
        var r = await CallAsync(token => _client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
            { SiteId = _settings.SiteId, Authorization = token }, null, ct), false, ct);
        IReadOnlyList<string> list = r.ReferralTypes?.ToList() ?? [];
        _cache.Set("mb:referrals", list, RefDataTtl);
        return list;
    }

    public async Task<IReadOnlyList<string>> GetRequiredClientFieldsAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("mb:requiredfields", out IReadOnlyList<string>? cached) && cached is not null) return cached;
        var r = await CallAsync(token => _client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
            { SiteId = _settings.SiteId, Authorization = token }, null, ct), false, ct);
        IReadOnlyList<string> list = r.RequiredClientFields?.ToList() ?? [];
        _cache.Set("mb:requiredfields", list, RefDataTtl);
        return list;
    }

    // ---------------------------------------------------------------- classes

    /// <summary>Every class from <paramref name="from"/> to <paramref name="to"/> (site calendar days, inclusive).</summary>
    public Task<List<Class>> GetClassesAsync(StudioClock clock, DateOnly from, DateOnly to, bool schedulingWindow,
        IReadOnlyList<int>? classIds, CancellationToken ct) =>
        WalkAsync<Class>(async (offset, limit, c) =>
        {
            var r = await CallAsync(token => _client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _settings.SiteId,
                Authorization = token,
                RequestStartDateTime = clock.DateParam(from),
                RequestEndDateTime = clock.DateParam(to),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = schedulingWindow ? true : null,
                RequestClassIds = classIds,
                RequestLimit = limit,
                RequestOffset = offset,
            }, null, c), false, c);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        }, ct);

    // ---------------------------------------------------------------- appointments

    /// <summary>The start times (time of day) of the session type's daily grid.</summary>
    public async Task<List<TimeOnly>> GetSessionGridAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await CallAsync(token => _client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = _settings.SiteId,
            Authorization = token,
            RequestSessionTypeIds = [sessionTypeId],
        }, null, ct), false, ct);

        var entry = r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId);
        var times = new List<TimeOnly>();
        foreach (var text in entry?.ActiveSessionTimes ?? [])
        {
            if (TimeOnly.TryParse(text, out var t)) times.Add(t);
            else if (DateTime.TryParse(text, out var dt)) times.Add(TimeOnly.FromDateTime(dt));
            else throw new StudioException(502, "The studio returned a session time that could not be read.");
        }

        return times.Distinct().OrderBy(t => t).ToList();
    }

    public Task<List<Availability>> GetBookableItemsAsync(StudioClock clock, int sessionTypeId, int locationId, DateOnly date,
        CancellationToken ct) =>
        WalkAsync<Availability>(async (offset, limit, c) =>
        {
            var r = await CallAsync(token => _client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _settings.SiteId,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId],
                RequestLocationIds = [locationId],
                RequestStartDate = clock.DateParam(date),
                RequestEndDate = clock.DateParam(date),
                RequestLimit = limit,
                RequestOffset = offset,
            }, null, c), false, c);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        }, ct);

    public Task<List<Appointment>> GetClientAppointmentsAsync(StudioClock clock, string clientId, DateOnly from, DateOnly to,
        IReadOnlyList<int>? appointmentIds, CancellationToken ct) =>
        WalkAsync<Appointment>(async (offset, limit, c) =>
        {
            var r = await CallAsync(token => _client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _settings.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestAppointmentIds = appointmentIds,
                RequestStartDate = clock.DateParam(from),
                RequestEndDate = clock.DateParam(to),
                RequestLimit = limit,
                RequestOffset = offset,
            }, null, c), false, c);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        }, ct);

    public Task<AddAppointmentResponse> AddAppointmentAsync(AddAppointmentRequest body, CancellationToken ct) =>
        CallAsync(token => _client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
            { SiteId = _settings.SiteId, Authorization = token, Body = body }, NoRetry, ct), true, ct);

    public Task<UpdateAppointmentResponse> CancelAppointmentAsync(long appointmentId, CancellationToken ct) =>
        CallAsync(token => _client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
        {
            SiteId = _settings.SiteId,
            Authorization = token,
            Body = new UpdateAppointmentRequest { AppointmentId = appointmentId, Execute = "cancel" },
        }, NoRetry, ct), true, ct);

    // ---------------------------------------------------------------- clients

    public Task<List<ClientWithSuspensionInfo>> FindClientsAsync(string searchText, CancellationToken ct) =>
        WalkAsync<ClientWithSuspensionInfo>(async (offset, limit, c) =>
        {
            var r = await CallAsync(token => _client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = _settings.SiteId,
                Authorization = token,
                RequestSearchText = searchText,
                RequestIncludeInactive = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, null, c), false, c);
            return (r.Clients, r.PaginationResponse?.TotalResults);
        }, ct);

    public Task<AddClientResponse> AddClientAsync(AddClientRequest body, CancellationToken ct) =>
        CallAsync(token => _client.ClientApi.AddClient(new AddClientOperationRequest
            { SiteId = _settings.SiteId, Authorization = token, Body = body }, NoRetry, ct), true, ct);

    public Task<List<VisitWithWaitlistInfo>> GetClientScheduleAsync(StudioClock clock, string clientId, DateOnly from, DateOnly to,
        CancellationToken ct) =>
        WalkAsync<VisitWithWaitlistInfo>(async (offset, limit, c) =>
        {
            var r = await CallAsync(token => _client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = _settings.SiteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = clock.DateParam(from),
                RequestEndDate = clock.DateParam(to),
                RequestLimit = limit,
                RequestOffset = offset,
            }, null, c), false, c);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        }, ct);

    public Task<AddClientToClassResponse> AddClientToClassAsync(string clientId, int classId, CancellationToken ct) =>
        CallAsync(token => _client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
        {
            SiteId = _settings.SiteId,
            Authorization = token,
            Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId },
        }, NoRetry, ct), true, ct);

    public Task<RemoveClientFromClassResponse> RemoveClientFromClassAsync(string clientId, int classId, int? visitId,
        CancellationToken ct) =>
        CallAsync(token => _client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
        {
            SiteId = _settings.SiteId,
            Authorization = token,
            Body = new RemoveClientFromClassRequest { ClassId = classId, ClientId = clientId, VisitId = visitId },
        }, NoRetry, ct), true, ct);

    // ---------------------------------------------------------------- staff

    public Task<List<Staff>> GetStaffAsync(CancellationToken ct) =>
        WalkAsync<Staff>(async (offset, limit, c) =>
        {
            var r = await CallAsync(token => _client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _settings.SiteId,
                Authorization = token,
                RequestLimit = limit,
                RequestOffset = offset,
            }, null, c), false, c);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        }, ct);
}
