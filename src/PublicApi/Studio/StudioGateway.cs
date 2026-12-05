using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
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
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Errors;
using MindbodyPublicApi.Models;
using Req = MindbodyPublicApi.Requests;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The only place that talks to the MINDBODY SDK. It owns the staff user token (issued, cached, refreshed before it
/// expires, re-issued once when the studio rejects it), the paging of every list, the caches that keep a long-running
/// process cheap, and the translation of every SDK failure into a <see cref="StudioException"/>.
/// </summary>
public class StudioGateway
{
    private const int PageSize = 200;
    private const int MaxPages = 100;
    private static readonly TimeSpan TokenRefreshMargin = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan SiteZoneTtl = TimeSpan.FromHours(12);
    private static readonly TimeSpan CatalogTtl = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan CredentialFailureTtl = TimeSpan.FromSeconds(60);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly IMemoryCache _cache;
    private readonly TimeProvider _time;
    private readonly ILogger<StudioGateway> _log;

    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenRefreshAt;
    private DateTimeOffset _credentialFailureUntil;

    private readonly Dictionary<string, SemaphoreSlim> _fillGates = new();

    public StudioGateway(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings, IMemoryCache cache,
        TimeProvider time, ILogger<StudioGateway> log)
    {
        _client = client;
        _settings = settings;
        _cache = cache;
        _time = time;
        _log = log;
    }

    private string SiteId => _settings.CurrentValue.SiteId!;

    // ───────────────────────── token ─────────────────────────

    private async Task<string> GetTokenAsync(string? rejected, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var current = _token;
        if (current is not null && now < _tokenRefreshAt && current != rejected) return current;

        await _tokenGate.WaitAsync(ct);
        try
        {
            now = _time.GetUtcNow();
            if (_token is not null && now < _tokenRefreshAt && _token != rejected) return _token;
            if (now < _credentialFailureUntil)
                throw new StudioException(424, "The studio integration is not configured correctly (staff sign-in was refused).", StudioFailure.Unavailable);

            var s = _settings.CurrentValue;
            try
            {
                var issued = await _client.UserToken.IssueToken(new Req.UserToken.IssueTokenRequest
                {
                    SiteId = s.SiteId!,
                    Body = new IssueRequest { Username = s.Username, Password = s.Password },
                }, cancellationToken: ct);

                if (string.IsNullOrEmpty(issued.AccessToken))
                    throw new StudioException(424, "The studio did not issue a staff token.", StudioFailure.Unavailable);

                _token = issued.AccessToken;
                var expires = issued.Expires ?? now.AddHours(24);
                var refreshAt = expires - TokenRefreshMargin;
                _tokenRefreshAt = refreshAt > now ? refreshAt : now.AddMinutes(1);
                _log.LogInformation("Issued a studio staff token, refresh at {RefreshAt:O}", _tokenRefreshAt);
                return _token;
            }
            catch (ApiException<IssueTokenError> ex)
            {
                _credentialFailureUntil = now + CredentialFailureTtl;
                _log.LogError("Studio staff sign-in refused with HTTP {Status}", (int)ex.StatusCode);
                throw new StudioException(424, "The studio integration is not configured correctly (staff sign-in was refused).", StudioFailure.Unavailable, ex);
            }
            catch (ResponseDeserializationException ex)
            {
                throw new StudioException(424, "The studio sent a response that could not be read.", StudioFailure.Unavailable, ex);
            }
            catch (SdkTimeoutException ex)
            {
                throw new StudioException(408, "The studio did not answer in time. Please try again.", StudioFailure.Unavailable, ex);
            }
            catch (SdkConnectionException ex)
            {
                throw new StudioException(424, "The studio could not be reached. Please try again.", StudioFailure.Unavailable, ex);
            }
            catch (AuthSchemeException ex)
            {
                throw new StudioException(424, "The studio integration is not configured correctly (API key).", StudioFailure.Unavailable, ex);
            }
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    // ───────────────────────── call + error translation ─────────────────────────

    /// <summary>Runs one SDK call with the staff token. A rejected token is re-issued and the call repeated once.</summary>
    public async Task<T> CallAsync<T>(Func<string, CancellationToken, Task<T>> op, CancellationToken ct)
    {
        string? rejected = null;
        for (var attempt = 0; ; attempt++)
        {
            var token = await GetTokenAsync(rejected, ct);
            try
            {
                return await op(token, ct);
            }
            catch (Exception ex) when (attempt == 0 && IsTokenRejection(ex))
            {
                _log.LogWarning("The studio rejected the staff token; issuing a new one");
                rejected = token;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not StudioException)
            {
                throw Translate(ex);
            }
        }
    }

    private static bool IsTokenRejection(Exception ex) =>
        ex is ApiException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } and not ResponseDeserializationException;

    public StudioException Translate(Exception ex)
    {
        switch (ex)
        {
            case StudioException se:
                return se;
            case SdkTimeoutException:
                _log.LogError(ex, "The studio did not answer in time");
                return new StudioException(408, "The studio did not answer in time. Please try again.", StudioFailure.UnknownOutcome, ex);
            case SdkConnectionException:
                _log.LogError(ex, "The studio could not be reached");
                return new StudioException(424, "The studio could not be reached. Please try again.", StudioFailure.UnknownOutcome, ex);
            case AuthSchemeException:
                _log.LogError(ex, "The studio API key is missing or rejected");
                return new StudioException(424, "The studio integration is not configured correctly (API key).", StudioFailure.Unavailable, ex);
            case ResponseDeserializationException rde:
                {
                    var code = (int)rde.StatusCode;
                    _log.LogError("The studio answered HTTP {Status} with a body that could not be read ({Target})", code, rde.TargetType?.Name);
                    if (code is >= 200 and < 300)
                        return new StudioException(424, "The studio answered, but the answer could not be read.", StudioFailure.UnknownOutcome, ex);
                    return FromStatus(code, null, ex);
                }
            case ApiException api:
                {
                    var code = (int)api.StatusCode;
                    var (message, errorCode) = ReadError(api);
                    _log.LogWarning("The studio refused a call with HTTP {Status} {Code}", code, errorCode);
                    return FromStatus(code, message, ex);
                }
            default:
                return new StudioException(424, "The studio call failed.", StudioFailure.UnknownOutcome, ex);
        }
    }

    private static StudioException FromStatus(int code, string? message, Exception inner)
    {
        message = string.IsNullOrWhiteSpace(message) ? null : message;
        return code switch
        {
            401 or 403 => new StudioException(424, "The studio rejected the integration's credentials.", StudioFailure.Unavailable, inner),
            429 => new StudioException(424, "The studio is busy. Please try again shortly.", StudioFailure.Unavailable, inner),
            >= 500 => new StudioException(424, "The studio is temporarily unavailable.", StudioFailure.UnknownOutcome, inner),
            404 => new StudioException(404, message ?? "The studio could not find that.", StudioFailure.ProviderRefused, inner),
            409 => new StudioException(409, message ?? "The studio reports a conflict.", StudioFailure.ProviderRefused, inner),
            _ => new StudioException(422, message ?? "The studio refused the request.", StudioFailure.ProviderRefused, inner),
        };
    }

    private static (string? Message, string? Code) ReadError(ApiException api)
    {
        try
        {
            var text = api is ApiException<RawError> raw ? raw.Error.ReadAsString() : null;
            if (text is null) return (null, null);
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
            {
                var m = e.TryGetProperty("Message", out var mm) && mm.ValueKind == JsonValueKind.String ? mm.GetString() : null;
                var c = e.TryGetProperty("Code", out var cc) && cc.ValueKind == JsonValueKind.String ? cc.GetString() : null;
                if (m is { Length: > 300 }) m = m[..300];
                return (m, c);
            }
        }
        catch (JsonException)
        {
            // an error body that is not the usual shape: the status alone is reported
        }
        return (null, null);
    }

    // ───────────────────────── paging ─────────────────────────

    private static async Task<(List<T> Items, bool Complete)> PageAsync<T>(
        Func<int, int, CancellationToken, Task<(IReadOnlyList<T>? Items, PaginationResponse? Page)>> fetch, CancellationToken ct)
    {
        var all = new List<T>();
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var (items, pg) = await fetch(offset, PageSize, ct);
            var got = items?.Count ?? 0;
            if (items is not null) all.AddRange(items);
            var size = pg?.PageSize ?? got;
            offset += size > 0 ? size : got;
            if (got == 0 || size == 0) return (all, true);
            if (pg?.TotalResults is { } total && offset >= total) return (all, true);
            if (pg?.TotalResults is null && got < PageSize) return (all, true);
        }
        return (all, false);
    }

    // ───────────────────────── site, catalogs ─────────────────────────

    public async Task<SiteClock> GetClockAsync(CancellationToken ct)
    {
        var zone = await GetOrCreateAsync("site-zone", SiteZoneTtl, async () =>
        {
            // GetSites sends no site header; its empty default authorization header is removed so the call is anonymous.
            var res = await CallAsync((_, c) => _client.SiteApi.GetSites(new Req.SiteApi.GetSitesOperationRequest
            {
                RequestSiteIds = [int.Parse(SiteId, CultureInfo.InvariantCulture)],
            }, new RequestOptions { Headers = [new HeaderParam("authorization", null)] }, c), ct);
            var site = res.Sites?.FirstOrDefault();
            try
            {
                return SiteClock.ResolveZone(site?.TimeZone);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                throw new StudioException(424, "The studio's time zone could not be determined.", StudioFailure.Unavailable, ex);
            }
        });
        return new SiteClock(zone, _time);
    }

    public Task<IReadOnlyList<Location>> GetLocationsAsync(CancellationToken ct) =>
        GetCompleteCatalogAsync("locations", () => PageAsync<Location>(async (o, l, c) =>
        {
            var r = await CallAsync((t, k) => _client.SiteApi.GetLocations(new Req.SiteApi.GetLocationsOperationRequest
            { SiteId = SiteId, Authorization = t, RequestLimit = l, RequestOffset = o }, cancellationToken: k), c);
            return (r.Locations, r.PaginationResponse);
        }, ct));

    public Task<IReadOnlyList<SessionType>> GetSessionTypesAsync(CancellationToken ct) =>
        GetCompleteCatalogAsync("session-types", () => PageAsync<SessionType>(async (o, l, c) =>
        {
            var r = await CallAsync((t, k) => _client.SiteApi.GetSessionTypes(new Req.SiteApi.GetSessionTypesOperationRequest
            { SiteId = SiteId, Authorization = t, RequestOnlineOnly = true, RequestLimit = l, RequestOffset = o }, cancellationToken: k), c);
            return (r.SessionTypes, r.PaginationResponse);
        }, ct));

    public Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct) =>
        GetOrCreateAsync<IReadOnlyList<string>>("referral-types", CatalogTtl, async () =>
        {
            var r = await CallAsync((t, k) => _client.ClientApi.GetClientReferralTypes(new Req.ClientApi.GetClientReferralTypesOperationRequest
            { SiteId = SiteId, Authorization = t }, cancellationToken: k), ct);
            return r.ReferralTypes ?? [];
        });

    public Task<IReadOnlyList<string>> GetRequiredClientFieldsAsync(CancellationToken ct) =>
        GetOrCreateAsync<IReadOnlyList<string>>("required-client-fields", CatalogTtl, async () =>
        {
            var r = await CallAsync((t, k) => _client.ClientApi.GetRequiredClientFields(new Req.ClientApi.GetRequiredClientFieldsRequest
            { SiteId = SiteId, Authorization = t }, cancellationToken: k), ct);
            return r.RequiredClientFields ?? [];
        });

    // A partial catalog is never used for validation, so an incomplete read fails instead of being cached.
    private Task<IReadOnlyList<T>> GetCompleteCatalogAsync<T>(string key, Func<Task<(List<T> Items, bool Complete)>> load) =>
        GetOrCreateAsync<IReadOnlyList<T>>(key, CatalogTtl, async () =>
        {
            var (items, complete) = await load();
            if (!complete) throw new StudioException(424, "The studio's list is too large to read completely.", StudioFailure.Unavailable);
            return items;
        });

    private async Task<T> GetOrCreateAsync<T>(string key, TimeSpan ttl, Func<Task<T>> load)
    {
        if (_cache.TryGetValue(key, out T? hit) && hit is not null) return hit;
        SemaphoreSlim gate;
        lock (_fillGates)
        {
            if (!_fillGates.TryGetValue(key, out gate!)) _fillGates[key] = gate = new SemaphoreSlim(1, 1);
        }
        await gate.WaitAsync();
        try
        {
            if (_cache.TryGetValue(key, out hit) && hit is not null) return hit;
            var value = await load();
            _cache.Set(key, value, ttl);
            return value;
        }
        finally
        {
            gate.Release();
        }
    }

    // ───────────────────────── classes ─────────────────────────

    /// <summary>Classes on the given site calendar days. The studio compares dates only, so callers filter by time themselves.</summary>
    public async Task<(List<Class> Items, bool Complete)> GetClassesAsync(DateOnly from, DateOnly to, IReadOnlyList<int>? classIds, CancellationToken ct)
    {
        var clock = await GetClockAsync(ct);
        return await PageAsync<Class>(async (o, l, c) =>
        {
            var r = await CallAsync((t, k) => _client.ClassApi.GetClasses(new Req.ClassApi.GetClassesOperationRequest
            {
                SiteId = SiteId,
                Authorization = t,
                RequestStartDateTime = clock.DayArg(from),
                RequestEndDateTime = clock.DayArg(to),
                RequestClassIds = classIds,
                RequestLimit = l,
                RequestOffset = o,
            }, cancellationToken: k), c);
            return (r.Classes, r.PaginationResponse);
        }, ct);
    }

    public Task<AddClientToClassResponse> AddClientToClassAsync(string clientId, int classId, CancellationToken ct) =>
        CallAsync((t, k) => _client.ClassApi.AddClientToClass(new Req.ClassApi.AddClientToClassOperationRequest
        {
            SiteId = SiteId,
            Authorization = t,
            Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId },
        }, cancellationToken: k), ct);

    public Task<RemoveClientFromClassResponse> RemoveClientFromClassAsync(string clientId, int classId, long visitId, CancellationToken ct) =>
        CallAsync((t, k) => _client.ClassApi.RemoveClientFromClass(new Req.ClassApi.RemoveClientFromClassOperationRequest
        {
            SiteId = SiteId,
            Authorization = t,
            Body = new RemoveClientFromClassRequest { ClientId = clientId, ClassId = classId, VisitId = checked((int)visitId) },
        }, cancellationToken: k), ct);

    // ───────────────────────── appointments ─────────────────────────

    /// <summary>The time-of-day grid of one session type (always complete, whatever the page size).</summary>
    public async Task<IReadOnlyList<TimeSpan>> GetSessionTimeGridAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await CallAsync((t, k) => _client.AppointmentApi.GetActiveSessionTimes(new Req.AppointmentApi.GetActiveSessionTimesOperationRequest
        {
            SiteId = SiteId,
            Authorization = t,
            RequestSessionTypeIds = [sessionTypeId],
            RequestLimit = 1,
        }, cancellationToken: k), ct);
        var entry = r.SessionTypeActiveSessionTimes?.FirstOrDefault(x => x.SessionTypeId == sessionTypeId);
        var times = new SortedSet<TimeSpan>();
        foreach (var s in entry?.ActiveSessionTimes ?? [])
        {
            if (TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var ts) && ts >= TimeSpan.Zero && ts < TimeSpan.FromDays(1)) times.Add(ts);
            else if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto)) times.Add(dto.UtcDateTime.TimeOfDay);
        }
        return times.ToList();
    }

    public async Task<List<Availability>> GetBookableItemsAsync(int sessionTypeId, DateOnly day, CancellationToken ct)
    {
        var clock = await GetClockAsync(ct);
        var (items, complete) = await PageAsync<Availability>(async (o, l, c) =>
        {
            var r = await CallAsync((t, k) => _client.AppointmentApi.GetBookableItems(new Req.AppointmentApi.GetBookableItemsOperationRequest
            {
                SiteId = SiteId,
                Authorization = t,
                RequestSessionTypeIds = [sessionTypeId],
                RequestStartDate = clock.DayArg(day),
                RequestEndDate = clock.DayArg(day),
                RequestIncludeResourceAvailability = true,
                RequestLimit = l,
                RequestOffset = o,
            }, cancellationToken: k), c);
            return (r.Availabilities, r.PaginationResponse);
        }, ct);
        if (!complete) throw new StudioException(408, "The trainer availability list is too large to read completely.", StudioFailure.Unavailable);
        return items;
    }

    public Task<AddAppointmentResponse> AddAppointmentAsync(AddAppointmentRequest body, CancellationToken ct) =>
        CallAsync((t, k) => _client.AppointmentApi.AddAppointment(new Req.AppointmentApi.AddAppointmentOperationRequest
        { SiteId = SiteId, Authorization = t, Body = body }, cancellationToken: k), ct);

    public Task<UpdateAppointmentResponse> CancelAppointmentAsync(long appointmentId, CancellationToken ct) =>
        CallAsync((t, k) => _client.AppointmentApi.UpdateAppointment(new Req.AppointmentApi.UpdateAppointmentOperationRequest
        {
            SiteId = SiteId,
            Authorization = t,
            Body = new UpdateAppointmentRequest { AppointmentId = appointmentId, Execute = "cancel" },
        }, cancellationToken: k), ct);

    public async Task<List<Appointment>> GetAppointmentsAsync(string clientId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var clock = await GetClockAsync(ct);
        var (items, complete) = await PageAsync<Appointment>(async (o, l, c) =>
        {
            var r = await CallAsync((t, k) => _client.AppointmentApi.GetStaffAppointments(new Req.AppointmentApi.GetStaffAppointmentsOperationRequest
            {
                SiteId = SiteId,
                Authorization = t,
                RequestClientId = clientId,
                RequestStartDate = clock.DayArg(from),
                RequestEndDate = clock.DayArg(to),
                RequestLimit = l,
                RequestOffset = o,
            }, cancellationToken: k), c);
            return (r.Appointments, r.PaginationResponse);
        }, ct);
        if (!complete) throw new StudioException(408, "The appointment list is too large to read completely.", StudioFailure.Unavailable);
        return items;
    }

    // ───────────────────────── clients ─────────────────────────

    public async Task<ClientWithSuspensionInfo?> GetClientAsync(string clientId, CancellationToken ct)
    {
        var r = await CallAsync((t, k) => _client.ClientApi.GetClients(new Req.ClientApi.GetClientsOperationRequest
        {
            SiteId = SiteId,
            Authorization = t,
            RequestClientIDs = [clientId],
            RequestIncludeInactive = true,
        }, cancellationToken: k), ct);
        return r.Clients?.FirstOrDefault(c => string.Equals(c.Id, clientId, StringComparison.OrdinalIgnoreCase));
    }

    public Task<AddClientResponse> AddClientAsync(AddClientRequest body, CancellationToken ct) =>
        CallAsync((t, k) => _client.ClientApi.AddClient(new Req.ClientApi.AddClientOperationRequest
        { SiteId = SiteId, Authorization = t, Body = body }, cancellationToken: k), ct);

    public async Task<List<VisitWithWaitlistInfo>> GetScheduleAsync(string clientId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var clock = await GetClockAsync(ct);
        var (items, complete) = await PageAsync<VisitWithWaitlistInfo>(async (o, l, c) =>
        {
            var r = await CallAsync((t, k) => _client.ClientApi.GetClientSchedule(new Req.ClientApi.GetClientScheduleOperationRequest
            {
                SiteId = SiteId,
                Authorization = t,
                RequestClientId = clientId,
                RequestStartDate = clock.DayArg(from),
                RequestEndDate = clock.DayArg(to),
                RequestLimit = l,
                RequestOffset = o,
            }, cancellationToken: k), c);
            return (r.Visits, r.PaginationResponse);
        }, ct);
        if (!complete) throw new StudioException(408, "The schedule is too large to read completely.", StudioFailure.Unavailable);
        return items;
    }

    // ───────────────────────── staff ─────────────────────────

    public Task<(List<Staff> Items, bool Complete)> GetStaffAsync(CancellationToken ct) =>
        PageAsync<Staff>(async (o, l, c) =>
        {
            var r = await CallAsync((t, k) => _client.StaffApi.GetStaff(new Req.StaffApi.GetStaffOperationRequest
            { SiteId = SiteId, Authorization = t, RequestLimit = l, RequestOffset = o }, cancellationToken: k), c);
            return (r.StaffMembers, r.PaginationResponse);
        }, ct);
}
