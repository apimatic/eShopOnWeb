using System;
using System.Collections.Generic;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The only place the Mindbody SDK is called. Every call carries the site id and the staff token, and every
/// failure leaves here as a <see cref="StudioException"/> with one mapping of failure kind to HTTP status.
/// </summary>
public class MindbodyGateway
{
    private const int PageSize = 100;
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenService _tokens;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly string _siteId;

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenService tokens, IConfiguration configuration, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _tokens = tokens;
        _logger = logger;
        _siteId = configuration[$"{MindbodySettings.SectionName}:SiteId"] ?? string.Empty;
    }

    // ---- date-times -------------------------------------------------------------------------------------------
    // Mindbody sends date-times as site-local wall clock with no offset, and the SDK pins them to the offset of the
    // machine it runs on. So read the clock part only, and send dates as the clock part with a zero offset.

    public static DateTime Wall(DateTimeOffset? value) =>
        DateTime.SpecifyKind(value?.DateTime ?? default, DateTimeKind.Unspecified);

    public static DateTimeOffset Wire(DateTime wall) =>
        new(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero);

    // ---- reads ------------------------------------------------------------------------------------------------

    public async Task<Site> GetSiteAsync(CancellationToken ct)
    {
        // GetSites has no SiteId member on its request record, so the header is added per call.
        var siteIdHeader = new RequestOptions { Headers = [new HeaderParam("SiteId", _siteId)] };
        var response = await CallAsync(token => _client.SiteApi.GetSites(new GetSitesOperationRequest
        {
            Authorization = token,
            RequestSiteIds = int.TryParse(_siteId, out var id) ? [id] : null
        }, siteIdHeader, ct), ct);
        return response.Sites is { Count: > 0 } sites ? sites[0] : throw new StudioException(502, "The studio site could not be read.");
    }

    public async Task<IReadOnlyList<Location>> GetLocationsAsync(CancellationToken ct)
    {
        var (items, truncated, _) = await PageAsync<Location>(5, async (offset, token) =>
        {
            var r = await _client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _siteId, Authorization = token, RequestLimit = PageSize, RequestOffset = offset
            }, null, ct);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        }, ct);
        return truncated ? throw new StudioException(503, "The studio locations could not be read completely.") : items;
    }

    public async Task<IReadOnlyList<SessionType>> GetSessionTypesAsync(CancellationToken ct)
    {
        var (items, truncated, _) = await PageAsync<SessionType>(5, async (offset, token) =>
        {
            var r = await _client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _siteId, Authorization = token, RequestOnlineOnly = true, RequestLimit = PageSize, RequestOffset = offset
            }, null, ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, ct);
        return truncated ? throw new StudioException(503, "The studio session types could not be read completely.") : items;
    }

    public async Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct)
    {
        var r = await CallAsync(token => _client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        {
            SiteId = _siteId, Authorization = token
        }, null, ct), ct);
        return r.ReferralTypes ?? [];
    }

    public async Task<IReadOnlyList<string>> GetRequiredClientFieldsAsync(CancellationToken ct)
    {
        var r = await CallAsync(token => _client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
        {
            SiteId = _siteId, Authorization = token
        }, null, ct), ct);
        return r.RequiredClientFields ?? [];
    }

    /// <summary>Classes between two site-local days (inclusive), optionally limited to some class ids.</summary>
    public Task<(IReadOnlyList<Class> Items, bool Truncated, int? Total)> GetClassesAsync(
        DateTime fromWall, DateTime toWall, IReadOnlyList<int>? classIds, bool hideCancelled, int maxPages, CancellationToken ct) =>
        PageAsync<Class>(maxPages, async (offset, token) =>
        {
            var r = await _client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _siteId,
                Authorization = token,
                RequestStartDateTime = Wire(fromWall),
                RequestEndDateTime = Wire(toWall),
                RequestClassIds = classIds,
                RequestHideCanceledClasses = hideCancelled,
                RequestSchedulingWindow = hideCancelled,
                RequestLimit = PageSize,
                RequestOffset = offset
            }, null, ct);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        }, ct);

    /// <summary>The start times of day for one session type (the per-type list is not paginated).</summary>
    public async Task<IReadOnlyList<string>> GetActiveSessionTimesAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await CallAsync(token => _client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = _siteId,
            Authorization = token,
            RequestSessionTypeIds = [sessionTypeId],
            RequestScheduleType = RequestScheduleType.Appointment
        }, null, ct), ct);

        foreach (var entry in r.SessionTypeActiveSessionTimes ?? [])
        {
            if (entry.SessionTypeId == sessionTypeId) return entry.ActiveSessionTimes ?? [];
        }
        return [];
    }

    public async Task<IReadOnlyList<Availability>> GetBookableItemsAsync(
        int sessionTypeId, DateTime dayWall, int? locationId, long? staffId, CancellationToken ct)
    {
        var (items, truncated, _) = await PageAsync<Availability>(5, async (offset, token) =>
        {
            var r = await _client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _siteId,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId],
                RequestStartDate = Wire(dayWall.Date),
                RequestEndDate = Wire(dayWall.Date.AddDays(1)),
                RequestLocationIds = locationId is null ? null : [locationId.Value],
                RequestStaffIds = staffId is null ? null : [staffId.Value],
                RequestLimit = PageSize,
                RequestOffset = offset
            }, null, ct);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        }, ct);
        // A partial list must never be read as "nobody is free".
        return truncated ? throw new StudioException(503, "The trainer availability could not be read completely.") : items;
    }

    public Task<(IReadOnlyList<Staff> Items, bool Truncated, int? Total)> GetStaffAsync(CancellationToken ct) =>
        PageAsync<Staff>(20, async (offset, token) =>
        {
            var r = await _client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _siteId, Authorization = token, RequestLimit = PageSize, RequestOffset = offset
            }, null, ct);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        }, ct);

    public async Task<IReadOnlyList<ClientDuplicate>> GetClientDuplicatesAsync(string? email, string? firstName, string? lastName, CancellationToken ct)
    {
        var (items, _, _) = await PageAsync<ClientDuplicate>(5, async (offset, token) =>
        {
            var r = await _client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
            {
                SiteId = _siteId, Authorization = token,
                RequestEmail = email, RequestFirstName = firstName, RequestLastName = lastName,
                RequestLimit = PageSize, RequestOffset = offset
            }, null, ct);
            return (r.ClientDuplicates, r.PaginationResponse?.TotalResults);
        }, ct);
        return items;
    }

    public async Task<IReadOnlyList<Visit>> GetVisitsAsync(string clientId, DateTime fromWall, DateTime toWall, CancellationToken ct)
    {
        var (items, truncated, _) = await PageAsync<Visit>(5, async (offset, token) =>
        {
            var r = await _client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = _siteId, Authorization = token, RequestClientId = clientId,
                RequestStartDate = Wire(fromWall), RequestEndDate = Wire(toWall),
                RequestLimit = PageSize, RequestOffset = offset
            }, null, ct);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        }, ct);
        if (truncated) throw new StudioException(503, "The studio visit history is too long to check right now.");
        return items;
    }

    public async Task<IReadOnlyList<Appointment>> GetAppointmentsAsync(string clientId, DateTime fromWall, DateTime toWall, CancellationToken ct)
    {
        var (items, truncated, _) = await PageAsync<Appointment>(5, async (offset, token) =>
        {
            var r = await _client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _siteId, Authorization = token, RequestClientId = clientId,
                RequestStartDate = Wire(fromWall), RequestEndDate = Wire(toWall),
                RequestLimit = PageSize, RequestOffset = offset
            }, null, ct);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        }, ct);
        if (truncated) throw new StudioException(503, "The studio appointment history is too long to check right now.");
        return items;
    }

    // ---- writes (the SDK never resends these; the app owns idempotency) ------------------------------------------

    public Task<AddClientResponse> AddClientAsync(AddClientRequest body, CancellationToken ct) =>
        CallAsync(token => _client.ClientApi.AddClient(new AddClientOperationRequest
        {
            SiteId = _siteId, Authorization = token, Body = body
        }, NoRetry, ct), ct, write: true);

    public Task<AddClientToClassResponse> AddClientToClassAsync(string clientId, int classId, CancellationToken ct) =>
        CallAsync(token => _client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
        {
            SiteId = _siteId,
            Authorization = token,
            Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, BookAsDropIn = true, SendEmail = false }
        }, NoRetry, ct), ct, write: true);

    public Task<RemoveClientFromClassResponse> RemoveClientFromClassAsync(string clientId, int classId, long? visitId, CancellationToken ct) =>
        CallAsync(token => _client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
        {
            SiteId = _siteId,
            Authorization = token,
            Body = new RemoveClientFromClassRequest
            {
                ClientId = clientId,
                ClassId = classId,
                VisitId = visitId is >= 0 and <= int.MaxValue ? (int)visitId.Value : null,
                SendEmail = false
            }
        }, NoRetry, ct), ct, write: true);

    public Task<AddAppointmentResponse> AddAppointmentAsync(AddAppointmentRequest body, CancellationToken ct) =>
        CallAsync(token => _client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
        {
            SiteId = _siteId, Authorization = token, Body = body
        }, NoRetry, ct), ct, write: true);

    public Task<UpdateAppointmentResponse> CancelAppointmentAsync(long appointmentId, CancellationToken ct) =>
        CallAsync(token => _client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
        {
            SiteId = _siteId,
            Authorization = token,
            Body = new UpdateAppointmentRequest { AppointmentId = appointmentId, Execute = "cancel", SendEmail = false }
        }, NoRetry, ct), ct, write: true);

    // ---- plumbing ---------------------------------------------------------------------------------------------

    /// <summary>Walks limit/offset pages to the end or to a page cap; the result says whether the cap cut it short.</summary>
    private async Task<(IReadOnlyList<T> Items, bool Truncated, int? Total)> PageAsync<T>(
        int maxPages, Func<int, string, Task<(IReadOnlyList<T>? Items, int? Total)>> fetch, CancellationToken ct)
    {
        var all = new List<T>();
        int? total = null;
        for (var page = 0; page < maxPages; page++)
        {
            var offset = page * PageSize;
            var (items, pageTotal) = await CallAsync(token => fetch(offset, token), ct);
            total = pageTotal ?? total;
            if (items is null || items.Count == 0) return (all, false, total);
            all.AddRange(items);
            if (total is not null && all.Count >= total) return (all, false, total);
            if (total is null && items.Count < PageSize) return (all, false, total);
        }
        _logger.LogWarning("Mindbody list stopped at the page cap of {Pages} pages", maxPages);
        return (all, true, total);
    }

    /// <summary>One call: staff token on, a refused token renewed once, every failure mapped.</summary>
    private async Task<T> CallAsync<T>(Func<string, Task<T>> call, CancellationToken ct, bool write = false)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await _tokens.GetAsync(ct);
            try
            {
                return await call(token);
            }
            catch (ApiException<RawError> ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                // 401 means nothing was processed: renew the staff token and go again once.
                _logger.LogWarning("Mindbody refused the staff token (401); issuing a new one");
                _tokens.Invalidate(token);
            }
            catch (ApiException<RawError> ex)
            {
                throw Translate(ex.StatusCode, ex.Error);
            }
            catch (ResponseDeserializationException ex)
            {
                var status = (int)ex.StatusCode;
                _logger.LogWarning("Mindbody answered HTTP {Status} with a body that could not be read ({Target})", status, ex.TargetType.Name);
                if (status is >= 200 and < 300)
                {
                    // The call may have succeeded and its result is unreadable.
                    throw new StudioException(502, "The studio system returned a response that could not be processed.", outcomeUnknown: write, inner: ex);
                }
                throw Translate(ex.StatusCode, null);
            }
            catch (SdkTimeoutException ex)
            {
                _logger.LogWarning("Mindbody call timed out: {Message}", ex.Message);
                throw new StudioException(504, "The studio system did not answer in time.", outcomeUnknown: write, inner: ex);
            }
            catch (SdkConnectionException ex)
            {
                _logger.LogWarning("Mindbody call failed to connect: {Message}", ex.Message);
                throw new StudioException(502, "The studio system could not be reached.", outcomeUnknown: write, inner: ex);
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError(ex, "Mindbody credentials are missing or could not be applied");
                throw new StudioException(503, "The studio system is not available right now.", inner: ex);
            }
        }
    }

    private StudioException Translate(HttpStatusCode status, RawError? raw)
    {
        string? code = null, message = null;
        if (raw is not null)
        {
            try
            {
                var model = raw.ReadAsJson<ApiErrorResponseModel>();
                code = model?.Error?.Code;
                message = model?.Error?.Message;
            }
            catch (JsonException)
            {
                // a gateway or proxy answered with something that is not JSON
            }
        }

        _logger.LogWarning("Mindbody refused a call: HTTP {Status}, code {Code}, reason {Reason}", (int)status, code, message);
        var s = (int)status;
        // Our credentials, our quota, or Mindbody being down is not the caller's fault.
        if (s is 401 or 403) return new StudioException(502, "The studio system is not available right now.", mindbodyCode: code);
        if (s == 429) return new StudioException(503, "The studio system is busy, try again shortly.", mindbodyCode: code);
        if (s >= 500) return new StudioException(502, "The studio system had a problem, try again shortly.", mindbodyCode: code);
        var reason = string.IsNullOrWhiteSpace(message) ? "The studio system refused the request." : message;
        return new StudioException(s == 404 ? 404 : 422, reason, mindbodyCode: code);
    }
}
