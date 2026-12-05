using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The only place that talks to Mindbody. Owns the staff user token (issued lazily, refreshed before it
/// expires, so the process can run for weeks), the site time zone cache, paging, and the translation of
/// every SDK failure into a <see cref="StudioException"/>.
/// </summary>
public class MindbodyGateway
{
    private const int PageSize = 100;
    private const int MaxPages = 500;
    private static readonly TimeSpan TokenRefreshMargin = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan DefaultTokenLifetime = TimeSpan.FromHours(1);
    private static readonly TimeSpan ZoneTtl = TimeSpan.FromHours(6);

    private readonly MindbodyPublicApiClient _client;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<MindbodyGateway> _logger;

    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private volatile string? _token;
    private DateTimeOffset _tokenRefreshAt;

    private readonly SemaphoreSlim _zoneLock = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _zoneExpires;

    public MindbodyGateway(MindbodyPublicApiClient client, IOptionsMonitor<MindbodySettings> settings,
        TimeProvider time, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _settings = settings;
        _time = time;
        _logger = logger;
    }

    public DateTimeOffset UtcNow => _time.GetUtcNow();
    private string SiteId => _settings.CurrentValue.SiteId!;

    // ───────────────────────── token ─────────────────────────

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        var current = _token;
        if (current is not null && _time.GetUtcNow() < _tokenRefreshAt)
            return current;

        await _tokenLock.WaitAsync(ct);
        try
        {
            current = _token;
            if (current is not null && _time.GetUtcNow() < _tokenRefreshAt)
                return current;

            var s = _settings.CurrentValue;
            var response = await _client.UserToken.IssueToken(new IssueTokenRequest
            {
                SiteId = s.SiteId!,
                Body = new IssueRequest { Username = s.Username, Password = s.Password },
            }, cancellationToken: ct);

            if (string.IsNullOrEmpty(response.AccessToken))
                throw new StudioException(503, "The studio service did not issue an access token.");

            var now = _time.GetUtcNow();
            var expires = response.Expires ?? now.Add(DefaultTokenLifetime);
            var refreshAt = expires - TokenRefreshMargin;
            if (refreshAt <= now)
                refreshAt = now.AddMinutes(1); // short-lived token: re-issue soon, never loop
            _tokenRefreshAt = refreshAt;
            _token = response.AccessToken;
            return response.AccessToken;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private void InvalidateToken(string usedToken)
    {
        // Only drop the token that failed, never a fresher one another request already issued.
        if (_token == usedToken)
            _token = null;
    }

    // ───────────────────── call + failure translation ─────────────────────

    private Task<T> Read<T>(string name, Func<string, CancellationToken, Task<T>> op, CancellationToken ct) =>
        Execute(name, op, isWrite: false, ct);

    private Task<T> Write<T>(string name, Func<string, CancellationToken, Task<T>> op, CancellationToken ct) =>
        Execute(name, op, isWrite: true, ct);

    private async Task<T> Execute<T>(string name, Func<string, CancellationToken, Task<T>> op, bool isWrite, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            string? token = null;
            try
            {
                token = await GetTokenAsync(ct);
                return await op(token, ct);
            }
            catch (ApiException ex) when (attempt == 0 && token is not null
                                          && ((int)ex.StatusCode == 401 || (!isWrite && (int)ex.StatusCode == 403)))
            {
                // The token may have been revoked or expired early: re-issue once and repeat the call.
                // A 401 means the write was not performed, so repeating it is safe.
                _logger.LogWarning("Mindbody {Operation} answered {Status}; refreshing the staff token", name, (int)ex.StatusCode);
                InvalidateToken(token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw Translate(name, ex, isWrite);
            }
        }
    }

    private Exception Translate(string name, Exception ex, bool isWrite)
    {
        switch (ex)
        {
            case StudioException se:
                return se;
            case ResponseDeserializationException rde:
                _logger.LogError(rde, "Mindbody {Operation}: unreadable response (status {Status})", name, (int)rde.StatusCode);
                if ((int)rde.StatusCode is >= 200 and < 300 && isWrite)
                    return new StudioOutcomeUnknownException(502, "The studio service answered with a response that could not be read.", rde);
                return new StudioException(502, "The studio service answered with a response that could not be read.", null, rde);
            case ApiException api:
            {
                var (code, message) = ReadError(api);
                var status = (int)api.StatusCode;
                _logger.LogWarning("Mindbody {Operation} failed: status {Status}, code {Code}", name, status, code);
                if (status is 401 or 403)
                    return new StudioException(502, "The studio service refused the application's credentials.", code, api);
                if (status == 429)
                    return new StudioException(503, "The studio service is busy, try again shortly.", code, api);
                if (status is >= 400 and < 500)
                    return new StudioException(422, message ?? "The studio service refused the request.", code, api);
                return new StudioException(502, "The studio service failed to answer.", code, api);
            }
            case SdkTimeoutException to:
                _logger.LogError(to, "Mindbody {Operation} timed out", name);
                return isWrite
                    ? new StudioOutcomeUnknownException(504, "The studio service did not answer in time.", to)
                    : new StudioException(504, "The studio service did not answer in time.", null, to);
            case SdkConnectionException conn:
                _logger.LogError(conn, "Mindbody {Operation} connection failure", name);
                return isWrite
                    ? new StudioOutcomeUnknownException(503, "The studio service could not be reached.", conn)
                    : new StudioException(503, "The studio service could not be reached.", null, conn);
            case AuthSchemeException auth:
                _logger.LogError(auth, "Mindbody {Operation}: credentials missing or unusable", name);
                return new StudioException(503, "The studio service is not configured correctly.", null, auth);
            default:
                _logger.LogError(ex, "Mindbody {Operation} failed unexpectedly", name);
                return new StudioException(502, "The studio service call failed.", null, ex);
        }
    }

    private static (string? Code, string? Message) ReadError(ApiException ex)
    {
        try
        {
            string? body = null;
            if (ex is ApiException<RawError> raw)
                body = raw.Error.ReadAsString();
            else if (ex is ApiException<MindbodyPublicApi.Errors.IssueTokenError> typed && typed.Error.TryGetRawError(out var r))
                body = r.ReadAsString();

            if (!string.IsNullOrWhiteSpace(body))
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
                {
                    var code = e.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                    var msg = e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                    return (code, msg);
                }
            }
        }
        catch (JsonException) { }
        return (null, null);
    }

    // ───────────────────────── paging ─────────────────────────

    private static async Task<List<T>> PageAll<T>(Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> fetch)
    {
        var all = new List<T>();
        for (var page = 0; page < MaxPages; page++)
        {
            var (items, total) = await fetch(PageSize, all.Count);
            if (items is null || items.Count == 0)
            {
                if (total is null || all.Count >= total) return all;
                throw new StudioException(502, "The studio service returned an incomplete list.");
            }
            all.AddRange(items);
            if (total is not null && all.Count >= total) return all;
            if (total is null && items.Count < PageSize) return all;
        }
        throw new StudioException(502, "The studio service returned too many pages.");
    }

    // ───────────────────────── site time zone ─────────────────────────

    public async Task<TimeZoneInfo> GetSiteZoneAsync(CancellationToken ct)
    {
        var cached = _zone;
        if (cached is not null && _time.GetUtcNow() < _zoneExpires) return cached;
        await _zoneLock.WaitAsync(ct);
        try
        {
            if (_zone is not null && _time.GetUtcNow() < _zoneExpires) return _zone;
            var siteId = int.Parse(SiteId);
            // No SiteIds filter: the sandbox refuses it for a token bound to the site; the list holds that site.
            var response = await Read("GetSites", (t, c) => _client.SiteApi.GetSites(new GetSitesOperationRequest { Authorization = t },
                // GetSites has no SiteId member on its request record, but the API still wants the header.
                new MindbodyPublicApi.Core.RequestOptions { Headers = new[] { new MindbodyPublicApi.Core.Models.HeaderParam("SiteId", SiteId) } },
                cancellationToken: c), ct);
            var site = response.Sites?.FirstOrDefault(s => s.Id == siteId) ?? response.Sites?.FirstOrDefault();
            var id = site?.TimeZone;
            if (string.IsNullOrWhiteSpace(id))
                throw new StudioException(502, "The studio's time zone is not available.");
            try { _zone = TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                throw new StudioException(502, $"The studio's time zone '{id}' is not known to this server.", null, e);
            }
            _zoneExpires = _time.GetUtcNow().Add(ZoneTtl);
            return _zone;
        }
        finally { _zoneLock.Release(); }
    }

    /// <summary>
    /// A calendar date as the studio's midnight. Mindbody converts a date-time that carries an offset into the
    /// studio's zone, so a date sent as UTC midnight would silently become the evening of the previous day.
    /// </summary>
    private async Task<DateTimeOffset> SiteDate(DateTime date, CancellationToken ct)
    {
        var zone = await GetSiteZoneAsync(ct);
        var wall = DateTime.SpecifyKind(date.Date, DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    // ───────────────────────── reads ─────────────────────────

    public async Task<List<Class>> GetClassesAsync(DateTime startDate, DateTime endDate, IReadOnlyList<int>? classIds, CancellationToken ct)
    {
        var sd = await SiteDate(startDate, ct);
        var ed = await SiteDate(endDate, ct);
        return await PageAll<Class>(async (limit, offset) =>
        {
            var r = await Read("GetClasses", (t, c) => _client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = SiteId,
                Authorization = t,
                RequestStartDateTime = sd,
                RequestEndDateTime = ed,
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestClassIds = classIds,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c), ct);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        });
    }

    public Task<List<SessionType>> GetSessionTypesAsync(CancellationToken ct) =>
        PageAll<SessionType>(async (limit, offset) =>
        {
            var r = await Read("GetSessionTypes", (t, c) => _client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = SiteId,
                Authorization = t,
                RequestOnlineOnly = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c), ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        });

    /// <summary>Start times of day (text as Mindbody returns them) for one session type. The per-type list is never paged.</summary>
    public async Task<IReadOnlyList<string>> GetActiveSessionTimesAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await Read("GetActiveSessionTimes", (t, c) => _client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = SiteId,
            Authorization = t,
            RequestSessionTypeIds = new[] { sessionTypeId },
            RequestLimit = PageSize,
            RequestOffset = 0,
        }, cancellationToken: c), ct);
        var entry = r.SessionTypeActiveSessionTimes?.FirstOrDefault(e => e.SessionTypeId == sessionTypeId);
        if (entry is null)
            throw new StudioException(502, "The studio service did not return times for this session type.");
        return entry.ActiveSessionTimes ?? Array.Empty<string>();
    }

    public async Task<List<Availability>> GetBookableItemsAsync(int sessionTypeId, long? staffId, int? locationId, DateTime day, CancellationToken ct)
    {
        var sd = await SiteDate(day, ct);
        return await PageAll<Availability>(async (limit, offset) =>
        {
            var r = await Read("GetBookableItems", (t, c) => _client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = SiteId,
                Authorization = t,
                RequestSessionTypeIds = new[] { sessionTypeId },
                RequestStaffIds = staffId is null ? null : new[] { staffId.Value },
                RequestLocationIds = locationId is null ? null : new[] { locationId.Value },
                RequestStartDate = sd,
                RequestEndDate = sd,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c), ct);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        });
    }

    public Task<List<Location>> GetLocationsAsync(CancellationToken ct) =>
        PageAll<Location>(async (limit, offset) =>
        {
            var r = await Read("GetLocations", (t, c) => _client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = SiteId,
                Authorization = t,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c), ct);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        });

    public async Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct)
    {
        var r = await Read("GetClientReferralTypes", (t, c) => _client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        {
            SiteId = SiteId,
            Authorization = t,
        }, cancellationToken: c), ct);
        return r.ReferralTypes ?? Array.Empty<string>();
    }

    public async Task<IReadOnlyList<string>> GetRequiredClientFieldsAsync(CancellationToken ct)
    {
        var r = await Read("GetRequiredClientFields", (t, c) => _client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
        {
            SiteId = SiteId,
            Authorization = t,
        }, cancellationToken: c), ct);
        return r.RequiredClientFields ?? Array.Empty<string>();
    }

    public async Task<string?> FindClientIdByEmailAsync(string email, CancellationToken ct)
    {
        var clients = await PageAll<ClientWithSuspensionInfo>(async (limit, offset) =>
        {
            var r = await Read("GetClients", (t, c) => _client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = SiteId,
                Authorization = t,
                RequestSearchText = email,
                RequestIncludeInactive = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c), ct);
            return (r.Clients, r.PaginationResponse?.TotalResults);
        });
        return clients.FirstOrDefault(x => string.Equals(x.Email, email, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    public async Task<string?> FindDuplicateClientIdAsync(string first, string last, string email, CancellationToken ct)
    {
        var dups = await PageAll<ClientDuplicate>(async (limit, offset) =>
        {
            var r = await Read("GetClientDuplicates", (t, c) => _client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
            {
                SiteId = SiteId,
                Authorization = t,
                RequestFirstName = first,
                RequestLastName = last,
                RequestEmail = email,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c), ct);
            return (r.ClientDuplicates, r.PaginationResponse?.TotalResults);
        });
        return dups.FirstOrDefault(d => string.Equals(d.Email, email, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    public async Task<List<VisitWithWaitlistInfo>> GetClientScheduleAsync(string clientId, DateTime fromDay, DateTime toDay, CancellationToken ct)
    {
        var sd = await SiteDate(fromDay, ct);
        var ed = await SiteDate(toDay, ct);
        return await PageAll<VisitWithWaitlistInfo>(async (limit, offset) =>
        {
            var r = await Read("GetClientSchedule", (t, c) => _client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = SiteId,
                Authorization = t,
                RequestClientId = clientId,
                RequestStartDate = sd,
                RequestEndDate = ed,
                RequestIncludeWaitlistEntries = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c), ct);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        });
    }

    public async Task<List<Appointment>> GetClientAppointmentsAsync(string clientId, DateTime fromDay, DateTime toDay, CancellationToken ct)
    {
        var sd = await SiteDate(fromDay, ct);
        var ed = await SiteDate(toDay, ct);
        return await PageAll<Appointment>(async (limit, offset) =>
        {
            var r = await Read("GetStaffAppointments", (t, c) => _client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = SiteId,
                Authorization = t,
                RequestClientId = clientId,
                RequestStartDate = sd,
                RequestEndDate = ed,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c), ct);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        });
    }

    public Task<List<Staff>> GetAllStaffAsync(bool includeInactive, CancellationToken ct) =>
        PageAll<Staff>(async (limit, offset) =>
        {
            var r = await Read("GetStaff", (t, c) => _client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = SiteId,
                Authorization = t,
                RequestIncludeInactive = includeInactive,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: c), ct);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        });

    // ───────────────────────── writes (single attempt; an unknown outcome is surfaced) ─────────────────────────

    public Task<AddClientResponse> AddClientAsync(AddClientRequest body, CancellationToken ct) =>
        Write("AddClient", (t, c) => _client.ClientApi.AddClient(new AddClientOperationRequest
        {
            SiteId = SiteId,
            Authorization = t,
            Body = body,
        }, cancellationToken: c), ct);

    public Task<AddClientToClassResponse> AddClientToClassAsync(string clientId, int classId, CancellationToken ct) =>
        Write("AddClientToClass", (t, c) => _client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
        {
            SiteId = SiteId,
            Authorization = t,
            Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId },
        }, cancellationToken: c), ct);

    public Task RemoveClientFromClassAsync(string clientId, int classId, int? visitId, CancellationToken ct) =>
        Write("RemoveClientFromClass", (t, c) => _client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
        {
            SiteId = SiteId,
            Authorization = t,
            Body = new RemoveClientFromClassRequest { ClientId = clientId, ClassId = classId, VisitId = visitId },
        }, cancellationToken: c), ct);

    public Task<AddAppointmentResponse> AddAppointmentAsync(string clientId, int locationId, int sessionTypeId, long staffId, DateTime siteWallStart, CancellationToken ct)
    {
        // StartDateTime is a studio wall-clock time. A DateTimeOffset is always serialized with an offset, which the
        // API does not read consistently (verified against the sandbox), so the member is left unset and the wall
        // time is sent as an offset-less string through the model's extension data.
        var body = new AddAppointmentRequest
        {
            ClientId = clientId,
            LocationId = locationId,
            SessionTypeId = sessionTypeId,
            StaffId = staffId,
        };
        body.AdditionalProperties.Set("StartDateTime", siteWallStart.ToString("yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
        return Write("AddAppointment", (t, c) => _client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
        {
            SiteId = SiteId,
            Authorization = t,
            Body = body,
        }, cancellationToken: c), ct);
    }

    public Task CancelAppointmentAsync(long appointmentId, CancellationToken ct) =>
        Write("UpdateAppointment", (t, c) => _client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
        {
            SiteId = SiteId,
            Authorization = t,
            Body = new UpdateAppointmentRequest { AppointmentId = appointmentId, Execute = "cancel" },
        }, cancellationToken: c), ct);
}
