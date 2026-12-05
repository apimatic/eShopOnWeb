using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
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

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The one place that calls the Mindbody SDK: attaches the staff token, bounds every request to a total
/// budget, walks every page of a list, and turns every SDK failure into a <see cref="StudioException"/>.
/// </summary>
public class MindbodyGateway
{
    /// <summary>Total time one inbound request may spend on the studio (all attempts, pages and calls).</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);
    private const int PageSize = 200;
    private const int MaxPages = 50;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MindbodyPublicApiClient _client;
    private readonly StudioTokenService _tokens;
    private readonly MindbodySettings _settings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, StudioTokenService tokens, IOptions<MindbodySettings> settings,
        IMemoryCache cache, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _tokens = tokens;
        _settings = settings.Value;
        _cache = cache;
        _logger = logger;
    }

    /// <summary>Creates a token that cancels on the caller's abort or after the total budget.</summary>
    public static CancellationTokenSource StartBudget(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        return cts;
    }

    // ---------------------------------------------------------------- call plumbing

    private async Task<T> CallAsync<T>(Func<string, RequestOptions?, CancellationToken, Task<T>> call, bool write,
        CancellationToken ct, int refusalStatus = 400)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = "";
            try
            {
                token = await _tokens.GetAsync(ct);
                return await call(token, write ? NoRetry : null, ct);
            }
            catch (ApiException ex) when (attempt == 0 && token.Length > 0
                                          && ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                // Our own staff token was rejected (expired / revoked): drop it and try once more with a fresh one.
                _tokens.Invalidate(token);
            }
            catch (Exception ex) when (ex is not StudioException)
            {
                throw Translate(ex, write, refusalStatus);
            }
        }
    }

    private StudioException Translate(Exception ex, bool write, int refusalStatus)
    {
        switch (ex)
        {
            case ApiException<RawError> api:
            {
                string? code = null, message = null;
                try
                {
                    var body = api.Error.ReadAsJson<ApiErrorResponseModel>();
                    code = body?.Error?.Code;
                    message = body?.Error?.Message;
                }
                catch (Exception) { /* body is not the documented JSON: keep it generic */ }

                _logger.LogWarning("Studio refused {Method} {Path}: HTTP {Status} {Code}",
                    api.Method, api.RequestUri?.AbsolutePath, (int)api.StatusCode, code);
                return MapStatus(api.StatusCode, code, message, refusalStatus, api);
            }
            case ResponseDeserializationException bad:
                _logger.LogError(bad, "Studio answer could not be read (HTTP {Status})", (int)bad.StatusCode);
                // a 2xx we cannot read means a write may have happened
                return (int)bad.StatusCode is >= 200 and < 300
                    ? new StudioException(502, "studio_error", "The studio returned an unreadable answer.", write, bad)
                    : MapStatus(bad.StatusCode, null, null, refusalStatus, bad);
            case ApiException api: // typed token-issue error or similar
                _logger.LogWarning("Studio call failed with HTTP {Status}", (int)api.StatusCode);
                return MapStatus(api.StatusCode, null, null, refusalStatus, api);
            case SdkTimeoutException:
                _logger.LogError(ex, "Studio call timed out (write={Write})", write);
                return new StudioException(504, "studio_timeout", "The studio did not answer in time.", write, ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Studio unreachable (write={Write})", write);
                return new StudioException(503, "studio_unreachable", "The studio could not be reached.", write, ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Studio credentials are missing or could not be applied");
                return new StudioException(502, "studio_credentials", "The studio service is not available.", false, ex);
            case OperationCanceledException:
                return new StudioException(504, "studio_timeout", "The studio did not answer in time.", write, ex);
            default:
                _logger.LogError(ex, "Unexpected studio failure");
                return new StudioException(502, "studio_error", "The studio service is not available.", false, ex);
        }
    }

    private static StudioException MapStatus(HttpStatusCode status, string? code, string? message, int refusalStatus, Exception inner)
    {
        var reason = string.IsNullOrWhiteSpace(message) ? "The studio refused the request." : message!;
        code = string.IsNullOrWhiteSpace(code) ? "studio_refused" : code!;
        return (int)status switch
        {
            404 => new StudioException(404, code, reason, false, inner),
            // our own credentials or quota: the caller did nothing wrong and cannot fix it
            401 or 403 => new StudioException(502, "studio_credentials", "The studio service is not available.", false, inner),
            408 or 429 => new StudioException(503, "studio_busy", "The studio is busy; try again shortly.", false, inner),
            >= 400 and < 500 => new StudioException(refusalStatus, code, reason, false, inner),
            _ => new StudioException(502, "studio_error", "The studio service is not available.", false, inner),
        };
    }

    private async Task<List<T>> AllPages<T>(
        Func<int, int, string, RequestOptions?, CancellationToken, Task<(IReadOnlyList<T>? Items, int? Total)>> page,
        CancellationToken ct, int refusalStatus = 400)
    {
        var all = new List<T>();
        for (var i = 0; i < MaxPages; i++)
        {
            var offset = all.Count;
            var (items, total) = await CallAsync((token, ro, c) => page(PageSize, offset, token, ro, c), false, ct, refusalStatus);
            var count = items?.Count ?? 0;
            if (items != null) all.AddRange(items);
            if (count == 0 || (total.HasValue && all.Count >= total.Value) || (!total.HasValue && count < PageSize)) return all;
        }
        // Never hand back a silently truncated list.
        throw new StudioException(503, "studio_incomplete", "The studio list is too large to return completely.");
    }

    // ---------------------------------------------------------------- reference data (cached)

    private async Task<T> Cached<T>(string key, Func<Task<T>> load) where T : class
    {
        if (_cache.TryGetValue(key, out T? hit) && hit != null) return hit;
        var value = await load();
        _cache.Set(key, value, CacheTtl);
        return value;
    }

    public Task<TimeZoneInfo> GetSiteZoneAsync(CancellationToken ct) => Cached("mb:zone", async () =>
    {
        // GetSites sends no site header of its own, so name the configured site explicitly.
        var response = await CallAsync((token, _, c) => _client.SiteApi.GetSites(
            new GetSitesOperationRequest { Authorization = token, RequestSiteIds = [int.Parse(_settings.SiteId!)] },
            new RequestOptions { Headers = [new HeaderParam("siteId", _settings.SiteId!)] },
            c), false, ct);
        var id = response.Sites?.FirstOrDefault()?.TimeZone;
        if (string.IsNullOrWhiteSpace(id))
            throw new StudioException(502, "studio_error", "The studio did not report its time zone.");
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            _logger.LogError(ex, "Unknown studio time zone {Zone}", id);
            throw new StudioException(502, "studio_error", "The studio time zone is not supported.", false, ex);
        }
    });

    public Task<List<Location>> GetLocationsAsync(CancellationToken ct) => Cached("mb:locations", () =>
        AllPages<Location>(async (limit, offset, token, ro, c) =>
        {
            var r = await _client.SiteApi.GetLocations(new GetLocationsOperationRequest
                { SiteId = _settings.SiteId!, Authorization = token, RequestLimit = limit, RequestOffset = offset }, ro, c);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        }, ct));

    public Task<List<SessionType>> GetSessionTypesAsync(CancellationToken ct) => Cached("mb:sessiontypes", () =>
        AllPages<SessionType>(async (limit, offset, token, ro, c) =>
        {
            var r = await _client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
                {
                    SiteId = _settings.SiteId!, Authorization = token, RequestOnlineOnly = true,
                    RequestLimit = limit, RequestOffset = offset,
                }, ro, c);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, ct));

    public Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct) => Cached("mb:referrals", async () =>
    {
        var r = await CallAsync((token, ro, c) => _client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = _settings.SiteId!, Authorization = token }, ro, c), false, ct);
        return r.ReferralTypes ?? [];
    });

    // ---------------------------------------------------------------- classes

    /// <summary>Midnight of a calendar date with a zero offset, so the studio reads exactly that date.</summary>
    private static DateTimeOffset DateOnlyStamp(DateTime d) =>
        new(DateTime.SpecifyKind(d.Date, DateTimeKind.Unspecified), TimeSpan.Zero);

    /// <summary>The last moment of a calendar date (zero offset), so a range ending on that date includes the whole day.</summary>
    private static DateTimeOffset EndOfDayStamp(DateTime d) =>
        new(DateTime.SpecifyKind(d.Date.AddDays(1).AddMilliseconds(-1), DateTimeKind.Unspecified), TimeSpan.Zero);

    public Task<List<Class>> GetClassesAsync(DateTime fromDate, DateTime toDate, IReadOnlyList<int>? classIds, string? clientId,
        bool schedulingWindow, CancellationToken ct) =>
        AllPages<Class>(async (limit, offset, token, ro, c) =>
        {
            var r = await _client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _settings.SiteId!,
                Authorization = token,
                RequestStartDateTime = DateOnlyStamp(fromDate),
                RequestEndDateTime = EndOfDayStamp(toDate),
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = schedulingWindow ? true : null,
                RequestClassIds = classIds,
                RequestClientId = clientId,
                RequestLimit = limit,
                RequestOffset = offset,
            }, ro, c);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        }, ct);

    public async Task<AddClientToClassVisit> AddClientToClassAsync(string clientId, int classId, CancellationToken ct)
    {
        var r = await CallAsync((token, ro, c) => _client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
        {
            SiteId = _settings.SiteId!,
            Authorization = token,
            Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, BookAsDropIn = true },
        }, ro, c), true, ct, 409);
        return r.Visit ?? throw new StudioException(502, "studio_error", "The studio returned an unreadable answer.", true);
    }

    public Task RemoveClientFromClassAsync(string clientId, int classId, long visitId, CancellationToken ct) =>
        CallAsync((token, ro, c) => _client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
        {
            SiteId = _settings.SiteId!,
            Authorization = token,
            Body = new RemoveClientFromClassRequest { ClientId = clientId, ClassId = classId, VisitId = (int)visitId },
        }, ro, c), true, ct, 409);

    // ---------------------------------------------------------------- appointments

    public async Task<List<string>> GetActiveSessionTimesAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await CallAsync((token, ro, c) => _client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = _settings.SiteId!,
            Authorization = token,
            RequestSessionTypeIds = [sessionTypeId],
        }, ro, c), false, ct);
        // the per-session-type list is the complete (unpaged) set
        return r.SessionTypeActiveSessionTimes?.Where(s => s.SessionTypeId == sessionTypeId)
                   .SelectMany(s => s.ActiveSessionTimes ?? []).ToList()
               ?? [];
    }

    public Task<List<Availability>> GetBookableItemsAsync(int sessionTypeId, DateTime day, int? locationId, CancellationToken ct) =>
        AllPages<Availability>(async (limit, offset, token, ro, c) =>
        {
            var r = await _client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _settings.SiteId!,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId],
                RequestStartDate = DateOnlyStamp(day),
                RequestEndDate = EndOfDayStamp(day),
                RequestLocationIds = locationId.HasValue ? [locationId.Value] : null,
                RequestLimit = limit,
                RequestOffset = offset,
            }, ro, c);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        }, ct);

    public async Task<Appointment> AddAppointmentAsync(string clientId, int sessionTypeId, int locationId, long staffId,
        DateTime siteLocalStart, DateTime siteLocalEnd, CancellationToken ct)
    {
        var r = await CallAsync((token, ro, c) => _client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
        {
            SiteId = _settings.SiteId!,
            Authorization = token,
            Body = new AddAppointmentRequest
            {
                ClientId = clientId,
                LocationId = locationId,
                SessionTypeId = sessionTypeId,
                StaffId = staffId,
                // the studio reads the clock time as site-local: send that wall-clock time with a zero offset
                StartDateTime = new DateTimeOffset(DateTime.SpecifyKind(siteLocalStart, DateTimeKind.Unspecified), TimeSpan.Zero),
                EndDateTime = new DateTimeOffset(DateTime.SpecifyKind(siteLocalEnd, DateTimeKind.Unspecified), TimeSpan.Zero),
            },
        }, ro, c), true, ct, 409);
        return r.Appointment?.Id != null
            ? r.Appointment
            : throw new StudioException(502, "studio_error", "The studio returned an unreadable answer.", true);
    }

    public Task CancelAppointmentAsync(long appointmentId, CancellationToken ct) =>
        CallAsync((token, ro, c) => _client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
        {
            SiteId = _settings.SiteId!,
            Authorization = token,
            Body = new UpdateAppointmentRequest { AppointmentId = appointmentId, Execute = "cancel" },
        }, ro, c), true, ct, 409);

    // ---------------------------------------------------------------- clients

    public async Task<ClientWithSuspensionInfo?> FindClientAsync(string newId, CancellationToken ct)
    {
        var r = await CallAsync((token, ro, c) => _client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = _settings.SiteId!,
            Authorization = token,
            RequestClientIDs = [newId],
            RequestIncludeInactive = true,
        }, ro, c), false, ct);
        return r.Clients?.FirstOrDefault(x => string.Equals(x.Id, newId, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<string> AddClientAsync(AddClientRequest body, CancellationToken ct)
    {
        var r = await CallAsync((token, ro, c) => _client.ClientApi.AddClient(new AddClientOperationRequest
        {
            SiteId = _settings.SiteId!,
            Authorization = token,
            Body = body,
        }, ro, c), true, ct, 409);
        var id = r.Client?.Id;
        return string.IsNullOrWhiteSpace(id)
            ? throw new StudioException(502, "studio_error", "The studio returned an unreadable answer.", true)
            : id;
    }

    public Task<List<VisitWithWaitlistInfo>> GetClientScheduleAsync(string clientId, DateTime from, DateTime to, CancellationToken ct) =>
        AllPages<VisitWithWaitlistInfo>(async (limit, offset, token, ro, c) =>
        {
            var r = await _client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = _settings.SiteId!,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = DateOnlyStamp(from),
                RequestEndDate = EndOfDayStamp(to),
                RequestLimit = limit,
                RequestOffset = offset,
            }, ro, c);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        }, ct);

    // ---------------------------------------------------------------- staff

    public Task<List<Staff>> GetStaffAsync(bool includeInactive, CancellationToken ct) =>
        AllPages<Staff>(async (limit, offset, token, ro, c) =>
        {
            var r = await _client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _settings.SiteId!,
                Authorization = token,
                RequestIncludeInactive = includeInactive,
                RequestLimit = limit,
                RequestOffset = offset,
            }, ro, c);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        }, ct);
}
