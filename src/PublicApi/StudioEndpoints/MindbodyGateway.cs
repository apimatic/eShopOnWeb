using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using Mb = MindbodyPublicApi.Models;
using Rq = MindbodyPublicApi.Requests;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The one place that talks to Mindbody: staff-token handling, total call budget, error translation,
/// short-lived caches (all with absolute expiry, the app runs for weeks) and capped page walking.
/// </summary>
public class MindbodyGateway
{
    public const int PageSize = 100;
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodyOptions _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;

    public MindbodyGateway(MindbodyPublicApiClient client, IOptions<MindbodyOptions> options, IMemoryCache cache,
        ILogger<MindbodyGateway> logger, TimeProvider time)
    {
        _client = client;
        _options = options.Value;
        _cache = cache;
        _logger = logger;
        _time = time;
    }

    public string SiteId => _options.SiteId!;

    /// <summary>Creates a token source that bounds everything one endpoint request does against the studio.</summary>
    public static CancellationTokenSource Bound(CancellationToken requestAborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        return cts;
    }

    // ---------------------------------------------------------------- staff token

    private bool TokenUsable() => _token is not null && _tokenExpires - _time.GetUtcNow() > TimeSpan.FromHours(1);

    private async Task<string> TokenAsync(bool forceNew, CancellationToken ct)
    {
        if (!forceNew && TokenUsable()) return _token!;
        await _tokenLock.WaitAsync(ct);
        try
        {
            if (!forceNew && TokenUsable()) return _token!;
            try
            {
                var response = await _client.UserToken.IssueToken(new Rq.UserToken.IssueTokenRequest
                {
                    SiteId = SiteId,
                    Body = new Mb.IssueRequest { Username = _options.Username, Password = _options.Password },
                }, NoRetry, ct);
                if (string.IsNullOrWhiteSpace(response.AccessToken))
                    throw new StudioException(502, "The studio integration is not available.");
                _token = response.AccessToken;
                _tokenExpires = response.Expires ?? _time.GetUtcNow().AddHours(24);
                _logger.LogInformation("Studio staff token issued, expires {Expires}", _tokenExpires);
                return _token;
            }
            catch (ApiException ex)
            {
                _token = null;
                _logger.LogError("Studio staff token refused: HTTP {Status}", (int)ex.StatusCode);
                throw new StudioException(502, "The studio integration is not available.", ex);
            }
            catch (AuthSchemeException ex)
            {
                throw new StudioException(502, "The studio integration is not available.", ex);
            }
            catch (SdkException ex)
            {
                throw new StudioException(504, "The studio did not answer in time.", ex);
            }
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    // ---------------------------------------------------------------- call wrappers

    private static bool IsAuthRefusal(StudioException ex) =>
        ex is not StudioUnknownOutcomeException && ex.InnerException is ApiException api && (int)api.StatusCode is 401 or 403;

    /// <summary>A read: one re-issue of the staff token when Mindbody refuses it; the SDK may retry (GET).</summary>
    private async Task<T> ReadAsync<T>(Func<string, RequestOptions?, Task<T>> call, CancellationToken ct)
    {
        var token = await TokenAsync(false, ct);
        try
        {
            return await Translate(() => call(token, null));
        }
        catch (StudioException ex) when (IsAuthRefusal(ex))
        {
            token = await TokenAsync(true, ct);
            return await Translate(() => call(token, null));
        }
    }

    /// <summary>A write: never resent by the SDK; a lost connection surfaces as an unknown outcome.</summary>
    private async Task<T> WriteAsync<T>(Func<string, RequestOptions, Task<T>> call, CancellationToken ct)
    {
        var token = await TokenAsync(false, ct);
        try
        {
            return await Translate(() => call(token, NoRetry), writeCall: true);
        }
        catch (StudioException ex) when (IsAuthRefusal(ex))
        {
            // Refused before it ran (stale token): re-issue and send once more.
            token = await TokenAsync(true, ct);
            return await Translate(() => call(token, NoRetry), writeCall: true);
        }
    }

    private async Task<T> Translate<T>(Func<Task<T>> call, bool writeCall = false)
    {
        try
        {
            return await call();
        }
        catch (ApiException ex)
        {
            // Covers ApiException<TError> and ResponseDeserializationException.
            var status = (int)ex.StatusCode;
            if (ex is ResponseDeserializationException && status is >= 200 and < 300)
            {
                if (writeCall) throw new StudioUnknownOutcomeException(ex);
                throw new StudioException(502, "The studio returned a response that could not be processed.", ex);
            }
            _logger.LogWarning("Studio call failed: {Method} HTTP {Status}", ex.Method, status);
            if (status is 401 or 403) throw new StudioException(502, "The studio integration is not available.", ex);
            if (status == 429) throw new StudioException(503, "The studio is busy, try again shortly.", ex);
            if (status is >= 400 and < 500) throw new StudioException(status == 404 ? 404 : 422, ProviderReason(ex), ex);
            if (writeCall && status >= 500) throw new StudioUnknownOutcomeException(ex);
            throw new StudioException(502, "The studio is not available.", ex);
        }
        catch (SdkConnectionException ex)
        {
            if (writeCall) throw new StudioUnknownOutcomeException(ex);
            throw new StudioException(504, "The studio did not answer in time.", ex);
        }
        catch (AuthSchemeException ex)
        {
            throw new StudioException(502, "The studio integration is not available.", ex);
        }
    }

    private static string ProviderReason(ApiException ex)
    {
        try
        {
            if (ex is ApiException<RawError> raw)
            {
                var body = JsonSerializer.Deserialize<Mb.ApiErrorResponseModel>(raw.Error.ReadAsString());
                if (!string.IsNullOrWhiteSpace(body?.Error?.Message)) return body!.Error!.Message!;
            }
        }
        catch (Exception)
        {
            // fall through to the generic reason
        }
        return "The studio refused the request.";
    }

    // ---------------------------------------------------------------- site

    public async Task<TimeZoneInfo> SiteZoneAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue("mb:zone", out TimeZoneInfo? cached) && cached is not null) return cached;
        // GetSites' request record has no SiteId member, but a site-bound staff token is refused without that header.
        var withSite = new RequestOptions { Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("SiteId", SiteId)] };
        var response = await ReadAsync((tok, ro) => _client.SiteApi.GetSites(new Rq.SiteApi.GetSitesOperationRequest
        {
            Authorization = tok,
            RequestSiteIds = [int.TryParse(SiteId, out var id) ? id : 0],
        }, withSite, ct), ct);
        var zoneId = response.Sites?.FirstOrDefault()?.TimeZone;
        TimeZoneInfo zone;
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId ?? "UTC");
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            _logger.LogError("Studio site time zone could not be resolved");
            throw new StudioException(502, "The studio time zone is not available.", ex);
        }
        _cache.Set("mb:zone", zone, TimeSpan.FromHours(1));
        return zone;
    }

    public Task<IReadOnlyList<Mb.Location>> LocationsAsync(CancellationToken ct) =>
        CachedAsync("mb:locations", async () =>
            (IReadOnlyList<Mb.Location>)(await PagedAsync((tok, ro, limit, offset) => _client.SiteApi.GetLocations(
                new Rq.SiteApi.GetLocationsOperationRequest
                {
                    SiteId = SiteId, Authorization = tok, RequestLimit = limit, RequestOffset = offset,
                }, ro, ct), r => r.Locations, r => r.PaginationResponse, 5, ct)).Items);

    public Task<IReadOnlyList<Mb.SessionType>> SessionTypesAsync(CancellationToken ct) =>
        CachedAsync("mb:sessiontypes", async () =>
            (IReadOnlyList<Mb.SessionType>)(await PagedAsync((tok, ro, limit, offset) => _client.SiteApi.GetSessionTypes(
                new Rq.SiteApi.GetSessionTypesOperationRequest
                {
                    SiteId = SiteId, Authorization = tok, RequestOnlineOnly = true, RequestLimit = limit, RequestOffset = offset,
                }, ro, ct), r => r.SessionTypes, r => r.PaginationResponse, 5, ct)).Items);

    public Task<IReadOnlyList<string>> ReferralTypesAsync(CancellationToken ct) =>
        CachedAsync("mb:referrals", async () =>
        {
            var r = await ReadAsync((tok, ro) => _client.ClientApi.GetClientReferralTypes(
                new Rq.ClientApi.GetClientReferralTypesOperationRequest { SiteId = SiteId, Authorization = tok }, ro, ct), ct);
            return (IReadOnlyList<string>)(r.ReferralTypes ?? []);
        });

    private async Task<IReadOnlyList<T>> CachedAsync<T>(string key, Func<Task<IReadOnlyList<T>>> load)
    {
        if (_cache.TryGetValue(key, out IReadOnlyList<T>? hit) && hit is not null) return hit;
        var value = await load();
        _cache.Set(key, value, TimeSpan.FromSeconds(60));
        return value;
    }

    // ---------------------------------------------------------------- paging

    public record PagedResult<T>(List<T> Items, bool Truncated, int? Total);

    /// <summary>Walks limit/offset pages, at most <paramref name="maxPages"/>; the result says when it was cut short.</summary>
    public async Task<PagedResult<TItem>> PagedAsync<TResp, TItem>(
        Func<string, RequestOptions?, int, int, Task<TResp>> fetch,
        Func<TResp, IReadOnlyList<TItem>?> items, Func<TResp, Mb.PaginationResponse?> pagination,
        int maxPages, CancellationToken ct)
    {
        var all = new List<TItem>();
        int? total = null;
        for (var page = 0; page < maxPages; page++)
        {
            var offset = page * PageSize;
            var response = await ReadAsync((tok, ro) => fetch(tok, ro, PageSize, offset), ct);
            var batch = items(response) ?? [];
            all.AddRange(batch);
            total = pagination(response)?.TotalResults ?? total;
            if (batch.Count == 0) return new(all, false, total ?? all.Count);
            if (total is not null && offset + batch.Count >= total) return new(all, false, total);
            if (total is null && batch.Count < PageSize) return new(all, false, all.Count);
        }
        return new(all, true, total);
    }

    // ---------------------------------------------------------------- operations

    public Task<PagedResult<Mb.Class>> ClassesAsync(DateTimeOffset start, DateTimeOffset end, IReadOnlyList<int>? ids,
        bool schedulingWindow, CancellationToken ct) =>
        PagedAsync((tok, ro, limit, offset) => _client.ClassApi.GetClasses(new Rq.ClassApi.GetClassesOperationRequest
        {
            SiteId = SiteId, Authorization = tok,
            RequestStartDateTime = start, RequestEndDateTime = end,
            RequestClassIds = ids, RequestHideCanceledClasses = true,
            RequestSchedulingWindow = schedulingWindow ? true : null,
            RequestLimit = limit, RequestOffset = offset,
        }, ro, ct), r => r.Classes, r => r.PaginationResponse, 5, ct);

    public Task<Mb.GetActiveSessionTimesResponse> ActiveSessionTimesAsync(int sessionTypeId, CancellationToken ct) =>
        ReadAsync((tok, ro) => _client.AppointmentApi.GetActiveSessionTimes(new Rq.AppointmentApi.GetActiveSessionTimesOperationRequest
        {
            SiteId = SiteId, Authorization = tok, RequestSessionTypeIds = [sessionTypeId],
        }, ro, ct), ct);

    public Task<PagedResult<Mb.Availability>> BookableItemsAsync(int sessionTypeId, int locationId, long staffId,
        DateTimeOffset start, DateTimeOffset end, CancellationToken ct) =>
        PagedAsync((tok, ro, limit, offset) => _client.AppointmentApi.GetBookableItems(new Rq.AppointmentApi.GetBookableItemsOperationRequest
        {
            SiteId = SiteId, Authorization = tok, RequestSessionTypeIds = [sessionTypeId],
            RequestLocationIds = [locationId], RequestStaffIds = [staffId],
            RequestStartDate = start, RequestEndDate = end, RequestLimit = limit, RequestOffset = offset,
        }, ro, ct), r => r.Availabilities, r => r.PaginationResponse, 3, ct);

    public Task<PagedResult<Mb.Staff>> StaffAsync(CancellationToken ct) =>
        PagedAsync((tok, ro, limit, offset) => _client.StaffApi.GetStaff(new Rq.StaffApi.GetStaffOperationRequest
        {
            SiteId = SiteId, Authorization = tok, RequestIncludeInactive = true, RequestLimit = limit, RequestOffset = offset,
        }, ro, ct), r => r.StaffMembers, r => r.PaginationResponse, 10, ct);

    public async Task<bool> ClientExistsAsync(string clientId, CancellationToken ct)
    {
        var r = await ReadAsync((tok, ro) => _client.ClientApi.GetClients(new Rq.ClientApi.GetClientsOperationRequest
        {
            SiteId = SiteId, Authorization = tok, RequestClientIDs = [clientId],
        }, ro, ct), ct);
        return r.Clients?.Any(c => string.Equals(c.Id, clientId, StringComparison.OrdinalIgnoreCase)) == true;
    }

    public Task<Mb.AddClientResponse> AddClientAsync(Mb.AddClientRequest body, CancellationToken ct) =>
        WriteAsync((tok, ro) => _client.ClientApi.AddClient(new Rq.ClientApi.AddClientOperationRequest
        {
            SiteId = SiteId, Authorization = tok, Body = body,
        }, ro, ct), ct);

    public Task<Mb.AddClientToClassResponse> AddClientToClassAsync(string clientId, int classId, CancellationToken ct) =>
        WriteAsync((tok, ro) => _client.ClassApi.AddClientToClass(new Rq.ClassApi.AddClientToClassOperationRequest
        {
            SiteId = SiteId, Authorization = tok,
            Body = new Mb.AddClientToClassRequest { ClientId = clientId, ClassId = classId, BookAsDropIn = true, SendEmail = false },
        }, ro, ct), ct);

    public async Task<IReadOnlyList<Mb.Visit>> ClassVisitsAsync(int classId, CancellationToken ct)
    {
        var r = await ReadAsync((tok, ro) => _client.ClassApi.GetClassVisits(new Rq.ClassApi.GetClassVisitsOperationRequest
        {
            SiteId = SiteId, Authorization = tok, RequestClassId = classId,
        }, ro, ct), ct);
        return r.Class?.Visits ?? [];
    }

    public Task<Mb.RemoveClientFromClassResponse> RemoveClientFromClassAsync(string clientId, int classId, long? visitId, CancellationToken ct) =>
        WriteAsync((tok, ro) => _client.ClassApi.RemoveClientFromClass(new Rq.ClassApi.RemoveClientFromClassOperationRequest
        {
            SiteId = SiteId, Authorization = tok,
            Body = new Mb.RemoveClientFromClassRequest
            {
                ClientId = clientId, ClassId = classId, VisitId = visitId is null ? null : (int)visitId, LateCancel = false, SendEmail = false,
            },
        }, ro, ct), ct);

    public Task<Mb.AddAppointmentResponse> AddAppointmentAsync(Mb.AddAppointmentRequest body, CancellationToken ct) =>
        WriteAsync((tok, ro) => _client.AppointmentApi.AddAppointment(new Rq.AppointmentApi.AddAppointmentOperationRequest
        {
            SiteId = SiteId, Authorization = tok, Body = body,
        }, ro, ct), ct);

    public Task<Mb.UpdateAppointmentResponse> CancelAppointmentAsync(long appointmentId, CancellationToken ct) =>
        WriteAsync((tok, ro) => _client.AppointmentApi.UpdateAppointment(new Rq.AppointmentApi.UpdateAppointmentOperationRequest
        {
            SiteId = SiteId, Authorization = tok,
            Body = new Mb.UpdateAppointmentRequest { AppointmentId = appointmentId, Execute = "cancel" },
        }, ro, ct), ct);

    public async Task<IReadOnlyList<Mb.Appointment>> StaffAppointmentsAsync(string? clientId, long? staffId,
        DateTimeOffset start, DateTimeOffset end, IReadOnlyList<long>? appointmentIds, CancellationToken ct)
    {
        var r = await ReadAsync((tok, ro) => _client.AppointmentApi.GetStaffAppointments(new Rq.AppointmentApi.GetStaffAppointmentsOperationRequest
        {
            SiteId = SiteId, Authorization = tok, RequestClientId = clientId,
            RequestStaffIds = staffId is null ? null : [staffId.Value],
            RequestStartDate = start, RequestEndDate = end, RequestAppointmentIds = appointmentIds?.Select(i => checked((int)i)).ToList(),
        }, ro, ct), ct);
        return r.Appointments ?? [];
    }
}
