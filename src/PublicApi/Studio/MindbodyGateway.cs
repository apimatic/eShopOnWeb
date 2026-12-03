using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public record PagedResult<T>(IReadOnlyList<T> Items, bool Truncated, int Total);

/// <summary>
/// The one place that calls the Mindbody SDK: adds site id and staff token, pages every list explicitly,
/// and turns every SDK failure into a <see cref="StudioException"/> with a caller-safe reason.
/// </summary>
public class MindbodyGateway
{
    private const int PAGE_SIZE = 100;
    private const int MAX_PAGES = 20;
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenService _tokens;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenService tokens,
        IOptionsMonitor<MindbodySettings> settings, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _tokens = tokens;
        _settings = settings;
        _logger = logger;
    }

    private string SiteId => _settings.CurrentValue.SiteId!;

    // ---- plumbing -------------------------------------------------------------------------------------

    private async Task<T> RunAsync<T>(string op, bool write, Func<string, Task<T>> call, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await _tokens.GetAsync(ct);
            try
            {
                return await call(token);
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && attempt == 0 && !write)
            {
                _tokens.Invalidate(token); // token revoked/expired early: re-issue once and repeat the read
            }
            catch (SdkException ex)
            {
                if (ex is ApiException<RawError> a && a.StatusCode == HttpStatusCode.Unauthorized) _tokens.Invalidate(token);
                throw Translate(op, ex);
            }
        }
    }

    private StudioException Translate(string op, Exception ex)
    {
        switch (ex)
        {
            case ApiException<RawError> a:
            {
                var status = (int)a.StatusCode;
                string? code = null, message = null;
                try
                {
                    var body = a.Error.ReadAsJson<ApiErrorResponseModel>();
                    code = body?.Error?.Code;
                    message = body?.Error?.Message;
                }
                catch (Exception) { /* not JSON (gateway page): no detail */ }
                _logger.LogWarning("Mindbody {Op} refused: HTTP {Status} code {Code}", op, status, code);
                if (status is 401 or 403)
                    return new StudioException(502, "The studio system is temporarily unavailable.", code, inner: ex);
                if (status == 429)
                    return new StudioException(503, "The studio system is busy; please try again shortly.", code, inner: ex);
                if (status == 408)
                    return new StudioException(504, "The studio system did not answer in time.", code, outcomeUnknown: true, inner: ex);
                if (status >= 400 && status < 500)
                    return new StudioException(422, string.IsNullOrWhiteSpace(message) ? "The studio system refused the request." : message!, code, inner: ex);
                return new StudioException(502, "The studio system is temporarily unavailable.", code, outcomeUnknown: true, inner: ex);
            }
            case ResponseDeserializationException r:
                _logger.LogError("Mindbody {Op} returned an unreadable body (HTTP {Status})", op, (int)r.StatusCode);
                return new StudioException(502, "The studio system returned a response that could not be processed.",
                    outcomeUnknown: (int)r.StatusCode is >= 200 and < 300, inner: ex);
            case ApiException a2:
                _logger.LogWarning("Mindbody {Op} failed: HTTP {Status}", op, (int)a2.StatusCode);
                return new StudioException(502, "The studio system is temporarily unavailable.", inner: ex);
            case SdkTimeoutException:
                _logger.LogWarning("Mindbody {Op} timed out", op);
                return new StudioException(504, "The studio system did not answer in time.", outcomeUnknown: true, inner: ex);
            case SdkConnectionException:
                _logger.LogWarning("Mindbody {Op} connection failure", op);
                return new StudioException(502, "The studio system is unreachable.", outcomeUnknown: true, inner: ex);
            default:
                _logger.LogError(ex, "Mindbody {Op} failed", op);
                return new StudioException(502, "The studio system is temporarily unavailable.", inner: ex);
        }
    }

    private async Task<PagedResult<T>> PageAsync<T>(string op, Func<string, int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> fetch, CancellationToken ct)
    {
        var all = new List<T>();
        var total = 0;
        for (var page = 0; page < MAX_PAGES; page++)
        {
            var offset = page * PAGE_SIZE;
            var (items, t) = await RunAsync(op, false, tok => fetch(tok, PAGE_SIZE, offset), ct);
            if (items != null) all.AddRange(items);
            total = t ?? all.Count;
            if (items == null || items.Count == 0 || all.Count >= total) return new PagedResult<T>(all, false, total);
        }
        return new PagedResult<T>(all, true, total);
    }

    // ---- reads ----------------------------------------------------------------------------------------

    public Task<PagedResult<Class>> GetClassesAsync(DateTimeOffset? start, DateTimeOffset? end, IReadOnlyList<int>? classIds,
        bool shopperView, string? clientId, CancellationToken ct) =>
        PageAsync<Class>("GetClasses", async (tok, limit, offset) =>
        {
            var r = await _client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = SiteId,
                Authorization = tok,
                RequestStartDateTime = start,
                RequestEndDateTime = end,
                RequestClassIds = classIds,
                RequestHideCanceledClasses = shopperView ? true : null,
                RequestSchedulingWindow = shopperView ? true : null,
                RequestClientId = clientId,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        }, ct);

    public Task<PagedResult<Location>> GetLocationsAsync(CancellationToken ct) =>
        PageAsync<Location>("GetLocations", async (tok, limit, offset) =>
        {
            var r = await _client.SiteApi.GetLocations(new GetLocationsOperationRequest
            { SiteId = SiteId, Authorization = tok, RequestLimit = limit, RequestOffset = offset }, cancellationToken: ct);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        }, ct);

    public Task<PagedResult<SessionType>> GetSessionTypesAsync(CancellationToken ct) =>
        PageAsync<SessionType>("GetSessionTypes", async (tok, limit, offset) =>
        {
            var r = await _client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            { SiteId = SiteId, Authorization = tok, RequestOnlineOnly = true, RequestLimit = limit, RequestOffset = offset }, cancellationToken: ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, ct);

    public async Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct)
    {
        var r = await RunAsync("GetClientReferralTypes", false, tok => _client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = SiteId, Authorization = tok }, cancellationToken: ct), ct);
        return r.ReferralTypes ?? new List<string>();
    }

    public async Task<IReadOnlyList<string>> GetRequiredClientFieldsAsync(CancellationToken ct)
    {
        var r = await RunAsync("GetRequiredClientFields", false, tok => _client.ClientApi.GetRequiredClientFields(
            new GetRequiredClientFieldsRequest { SiteId = SiteId, Authorization = tok }, cancellationToken: ct), ct);
        return r.RequiredClientFields ?? new List<string>();
    }

    public Task<GetActiveSessionTimesResponse> GetActiveSessionTimesAsync(int sessionTypeId, CancellationToken ct) =>
        RunAsync("GetActiveSessionTimes", false, tok => _client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            { SiteId = SiteId, Authorization = tok, RequestSessionTypeIds = new[] { sessionTypeId } }, cancellationToken: ct), ct);

    public Task<PagedResult<Availability>> GetBookableItemsAsync(int sessionTypeId, int? locationId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
        PageAsync<Availability>("GetBookableItems", async (tok, limit, offset) =>
        {
            var r = await _client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = SiteId,
                Authorization = tok,
                RequestSessionTypeIds = new[] { sessionTypeId },
                RequestLocationIds = locationId.HasValue ? new[] { locationId.Value } : null,
                RequestStartDate = from,
                RequestEndDate = to,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        }, ct);

    public Task<PagedResult<Staff>> GetStaffAsync(CancellationToken ct) =>
        PageAsync<Staff>("GetStaff", async (tok, limit, offset) =>
        {
            var r = await _client.StaffApi.GetStaff(new GetStaffOperationRequest
            { SiteId = SiteId, Authorization = tok, RequestIncludeInactive = true, RequestLimit = limit, RequestOffset = offset }, cancellationToken: ct);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        }, ct);

    public Task<PagedResult<VisitWithWaitlistInfo>> GetClientScheduleAsync(string clientId, DateTimeOffset start, DateTimeOffset end, CancellationToken ct) =>
        PageAsync<VisitWithWaitlistInfo>("GetClientSchedule", async (tok, limit, offset) =>
        {
            var r = await _client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = SiteId,
                Authorization = tok,
                RequestClientId = clientId,
                RequestStartDate = start,
                RequestEndDate = end,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        }, ct);

    public Task<PagedResult<Appointment>> GetClientAppointmentsAsync(string clientId, DateTimeOffset start, DateTimeOffset end, CancellationToken ct) =>
        PageAsync<Appointment>("GetStaffAppointments", async (tok, limit, offset) =>
        {
            var r = await _client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = SiteId,
                Authorization = tok,
                RequestClientId = clientId,
                RequestStartDate = start,
                RequestEndDate = end,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        }, ct);

    public async Task<IReadOnlyList<ClientWithSuspensionInfo>> FindClientsAsync(string searchText, CancellationToken ct)
    {
        var r = await RunAsync("GetClients", false, tok => _client.ClientApi.GetClients(new GetClientsOperationRequest
        { SiteId = SiteId, Authorization = tok, RequestSearchText = searchText, RequestIncludeInactive = true, RequestLimit = PAGE_SIZE }, cancellationToken: ct), ct);
        return r.Clients ?? new List<ClientWithSuspensionInfo>();
    }

    // ---- writes (never resent by the SDK; the caller settles an unknown outcome) -----------------------

    public Task<AddClientResponse> AddClientAsync(AddClientRequest body, CancellationToken ct) =>
        RunAsync("AddClient", true, tok => _client.ClientApi.AddClient(new AddClientOperationRequest
        { SiteId = SiteId, Authorization = tok, Body = body }, NoRetry, ct), ct);

    public Task<AddClientToClassResponse> AddClientToClassAsync(string clientId, int classId, CancellationToken ct) =>
        RunAsync("AddClientToClass", true, tok => _client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
        {
            SiteId = SiteId,
            Authorization = tok,
            Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId },
        }, NoRetry, ct), ct);

    public Task<RemoveClientFromClassResponse> RemoveClientFromClassAsync(string clientId, int classId, int? visitId, CancellationToken ct) =>
        RunAsync("RemoveClientFromClass", true, tok => _client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
        {
            SiteId = SiteId,
            Authorization = tok,
            Body = new RemoveClientFromClassRequest { ClientId = clientId, ClassId = classId, VisitId = visitId },
        }, NoRetry, ct), ct);

    public Task<AddAppointmentResponse> AddAppointmentAsync(AddAppointmentRequest body, CancellationToken ct) =>
        RunAsync("AddAppointment", true, tok => _client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
        { SiteId = SiteId, Authorization = tok, Body = body }, NoRetry, ct), ct);

    public Task<UpdateAppointmentResponse> CancelAppointmentAsync(long appointmentId, CancellationToken ct) =>
        RunAsync("UpdateAppointment", true, tok => _client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
        {
            SiteId = SiteId,
            Authorization = tok,
            Body = new UpdateAppointmentRequest { AppointmentId = appointmentId, Execute = "cancel" },
        }, NoRetry, ct), ct);
}
