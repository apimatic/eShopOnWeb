using System;
using System.Collections.Generic;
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
using MindbodyPublicApi.Models;
using Req = MindbodyPublicApi.Requests;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The only place that calls the Mindbody SDK. Adds the site and staff token to every call, re-issues the
/// token once when a call is refused, and turns every SDK failure into a <see cref="StudioException"/>
/// (or, for a write that may have landed, a <see cref="MindbodyUnknownOutcomeException"/>).
/// </summary>
public class MindbodyGateway
{
    public const int PageSize = 100;
    private static readonly TimeSpan ReferenceTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ReadAttemptTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(10);

    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenProvider _tokens;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens,
        IOptionsMonitor<MindbodySettings> settings, IMemoryCache cache, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _tokens = tokens;
        _settings = settings;
        _cache = cache;
        _logger = logger;
    }

    private delegate Task<T> Call<T>(string site, string token, RequestOptions options, CancellationToken ct);

    // ---------- call plumbing ----------

    private Task<T> ReadAsync<T>(string operation, Call<T> call, CancellationToken ct) =>
        ExecuteAsync(operation, call, new RequestOptions { Timeout = ReadAttemptTimeout, MaxRetries = 1 }, write: false, ct);

    /// <summary>A write runs on its own clock, not the caller's: a caller that gave up must not leave the write half-known.</summary>
    private async Task<T> WriteAsync<T>(string operation, Call<T> call)
    {
        using var cts = new CancellationTokenSource(WriteTimeout + TimeSpan.FromSeconds(8));
        return await ExecuteAsync(operation, call, new RequestOptions { Timeout = WriteTimeout, MaxRetries = 0 }, write: true, cts.Token);
    }

    private async Task<T> ExecuteAsync<T>(string operation, Call<T> call, RequestOptions options, bool write, CancellationToken ct)
    {
        var site = _settings.CurrentValue.SiteId!;
        for (var attempt = 0; ; attempt++)
        {
            var token = await _tokens.GetTokenAsync(ct);
            try
            {
                return await call(site, token, options, ct);
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                // Nothing was processed: drop the token and try once with a fresh one.
                _tokens.Invalidate(token);
                _logger.LogWarning("Mindbody refused the staff token on {Operation}; issuing a new one", operation);
            }
            catch (OperationCanceledException ex) when (write)
            {
                throw new MindbodyUnknownOutcomeException($"{operation} did not finish", ex);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not StudioException)
            {
                throw Translate(operation, ex, write);
            }
        }
    }

    private Exception Translate(string operation, Exception ex, bool write)
    {
        switch (ex)
        {
            case ApiException api when (int)api.StatusCode >= 200 && (int)api.StatusCode < 300:
                // A 2xx we could not read: the write may have happened.
                _logger.LogError("Mindbody {Operation} returned an unreadable success body", operation);
                return write
                    ? new MindbodyUnknownOutcomeException($"{operation} returned an unreadable response", ex)
                    : new StudioException(502, "The studio system returned a response that could not be processed.", ex);
            case ApiException api:
            {
                var (code, message) = ReadError(api);
                var status = (int)api.StatusCode;
                _logger.LogWarning("Mindbody {Operation} refused: HTTP {Status} {Code}", operation, status, code);
                var reason = string.IsNullOrWhiteSpace(message) ? $"The studio system refused the request ({code ?? "error"})." : message!;
                if (status is 401 or 403) return new StudioException(502, "The studio system refused this application's credentials.", ex);
                if (status == 429) return new StudioException(503, "The studio system is busy, try again shortly.", ex);
                if (status >= 500)
                    return write ? new MindbodyUnknownOutcomeException($"{operation} failed with HTTP {status}", ex)
                                 : new StudioException(502, "The studio system had a problem, try again shortly.", ex);
                return new StudioException(status is 404 or 409 or 422 ? status : 400, reason, ex);
            }
            case SdkTimeoutException:
                _logger.LogError("Mindbody {Operation} timed out", operation);
                return write ? new MindbodyUnknownOutcomeException($"{operation} timed out", ex)
                             : new StudioException(504, "The studio system did not answer in time.", ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Mindbody {Operation} could not be completed", operation);
                return write ? new MindbodyUnknownOutcomeException($"{operation} lost its connection", ex)
                             : new StudioException(502, "The studio system could not be reached.", ex);
            case AuthSchemeException:
                _logger.LogError(ex, "Mindbody credentials unusable on {Operation}", operation);
                return new StudioException(502, "The studio system could not be reached with this application's credentials.", ex);
            default:
                _logger.LogError(ex, "Unexpected failure in Mindbody {Operation}", operation);
                return ex;
        }
    }

    private static (string? Code, string? Message) ReadError(ApiException ex)
    {
        try
        {
            if (ex is ApiException<RawError> raw)
            {
                using var doc = JsonDocument.Parse(raw.Error.ReadAsString());
                if (doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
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

    /// <summary>Reads every page; the caller learns from <c>Complete</c> when the page cap cut the answer short.</summary>
    private static async Task<(List<T> Items, int Total, bool Complete)> PagedAsync<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> page, int maxPages)
    {
        var all = new List<T>();
        int? total = null;
        for (var i = 0; i < maxPages; i++)
        {
            var (items, t) = await page(all.Count, PageSize);
            total ??= t;
            if (items == null || items.Count == 0) return (all, total ?? all.Count, true);
            all.AddRange(items);
            if (total.HasValue && all.Count >= total.Value) return (all, total.Value, true);
            if (items.Count < PageSize && !total.HasValue) return (all, all.Count, true);
        }
        return (all, total ?? all.Count, false);
    }

    /// <summary>A validation read that cannot be completed is an error, never a verdict made from a partial list.</summary>
    private static async Task<List<T>> PagedCompleteAsync<T>(string what, Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> page, int maxPages = 50)
    {
        var (items, _, complete) = await PagedAsync(page, maxPages);
        if (!complete) throw new StudioException(502, $"The studio's {what} list is too long to read completely.");
        return items;
    }

    // ---------- reference data (short cache; never for the life of the process) ----------

    private async Task<T> CachedAsync<T>(string key, Func<Task<T>> load) where T : class
    {
        if (_cache.TryGetValue(key, out T? hit) && hit != null) return hit;
        var value = await load();
        _cache.Set(key, value, ReferenceTtl);
        return value;
    }

    public Task<TimeZoneInfo> GetSiteZoneAsync(CancellationToken ct) => CachedAsync("mb:zone", async () =>
    {
        var r = await ReadAsync("GetSites", (site, token, o, c) => _client.SiteApi.GetSites(new Req.SiteApi.GetSitesOperationRequest
        {
            RequestSiteIds = [int.Parse(site)],
            Authorization = token,
        }, new RequestOptions
        {
            Timeout = o.Timeout,
            MaxRetries = o.MaxRetries,
            // This request record has no site member; the site travels as a header.
            Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("siteId", site)],
        }, c), ct);
        var id = r.Sites?.FirstOrDefault()?.TimeZone;
        if (string.IsNullOrWhiteSpace(id)) throw new StudioException(502, "The studio's time zone is not known.");
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new StudioException(502, "The studio's time zone is not recognised.", ex);
        }
    });

    public Task<List<Location>> GetLocationsAsync(CancellationToken ct) => CachedAsync("mb:locations", () =>
        PagedCompleteAsync("location", async (offset, limit) =>
        {
            var r = await ReadAsync("GetLocations", (site, token, o, c) => _client.SiteApi.GetLocations(new Req.SiteApi.GetLocationsOperationRequest
            { SiteId = site, Authorization = token, RequestLimit = limit, RequestOffset = offset }, o, c), ct);
            return ((IReadOnlyList<Location>?)r.Locations, r.PaginationResponse?.TotalResults);
        }));

    public Task<List<SessionType>> GetSessionTypesAsync(CancellationToken ct) => CachedAsync("mb:sessiontypes", () =>
        PagedCompleteAsync("session type", async (offset, limit) =>
        {
            var r = await ReadAsync("GetSessionTypes", (site, token, o, c) => _client.SiteApi.GetSessionTypes(new Req.SiteApi.GetSessionTypesOperationRequest
            { SiteId = site, Authorization = token, RequestLimit = limit, RequestOffset = offset }, o, c), ct);
            return ((IReadOnlyList<SessionType>?)r.SessionTypes, r.PaginationResponse?.TotalResults);
        }));

    public Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct) => CachedAsync("mb:referrals", async () =>
    {
        var r = await ReadAsync("GetClientReferralTypes", (site, token, o, c) => _client.ClientApi.GetClientReferralTypes(
            new Req.ClientApi.GetClientReferralTypesOperationRequest { SiteId = site, Authorization = token }, o, c), ct);
        return (IReadOnlyList<string>)(r.ReferralTypes ?? []);
    });

    public Task<IReadOnlyList<string>> GetRequiredClientFieldsAsync(CancellationToken ct) => CachedAsync("mb:requiredfields", async () =>
    {
        var r = await ReadAsync("GetRequiredClientFields", (site, token, o, c) => _client.ClientApi.GetRequiredClientFields(
            new Req.ClientApi.GetRequiredClientFieldsRequest { SiteId = site, Authorization = token }, o, c), ct);
        return (IReadOnlyList<string>)(r.RequiredClientFields ?? []);
    });

    // ---------- classes ----------

    /// <summary>Classes from <paramref name="fromDay"/> to <paramref name="toDay"/> (dates in the site's zone).</summary>
    public async Task<(List<Class> Items, int Total, bool Complete)> GetClassesAsync(
        DateTime fromDay, DateTime toDay, IReadOnlyList<int>? classIds, string? clientId, CancellationToken ct, int maxPages = 10)
    {
        var zone = await GetSiteZoneAsync(ct);
        var start = SiteTime.ToOffset(fromDay.Date, zone);
        var end = SiteTime.ToOffset(toDay.Date, zone);
        return await PagedAsync<Class>(async (offset, limit) =>
        {
            var r = await ReadAsync("GetClasses", (site, token, o, c) => _client.ClassApi.GetClasses(new Req.ClassApi.GetClassesOperationRequest
            {
                SiteId = site,
                Authorization = token,
                RequestStartDateTime = start,
                RequestEndDateTime = end,
                RequestClassIds = classIds,
                RequestClientId = clientId,
                RequestLimit = limit,
                RequestOffset = offset,
            }, o, c), ct);
            return ((IReadOnlyList<Class>?)r.Classes, r.PaginationResponse?.TotalResults);
        }, maxPages);
    }

    public async Task<IReadOnlyList<string>> GetSessionStartTimesAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await ReadAsync("GetActiveSessionTimes", (site, token, o, c) => _client.AppointmentApi.GetActiveSessionTimes(
            new Req.AppointmentApi.GetActiveSessionTimesOperationRequest
            { SiteId = site, Authorization = token, RequestSessionTypeIds = [sessionTypeId] }, o, c), ct);
        // The per-type list is complete; the merged list is paged.
        var forType = r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes;
        return forType ?? [];
    }

    public async Task<List<Availability>> GetBookableItemsAsync(int sessionTypeId, int locationId, DateTimeOffset start, DateTimeOffset end, long? staffId, CancellationToken ct)
    {
        return await PagedCompleteAsync<Availability>("availability", async (offset, limit) =>
        {
            var r = await ReadAsync("GetBookableItems", (site, token, o, c) => _client.AppointmentApi.GetBookableItems(
                new Req.AppointmentApi.GetBookableItemsOperationRequest
                {
                    SiteId = site,
                    Authorization = token,
                    RequestSessionTypeIds = [sessionTypeId],
                    RequestLocationIds = [locationId],
                    RequestStaffIds = staffId.HasValue ? [staffId.Value] : null,
                    RequestStartDate = start,
                    RequestEndDate = end,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, o, c), ct);
            return ((IReadOnlyList<Availability>?)r.Availabilities, r.PaginationResponse?.TotalResults);
        }, 10);
    }

    // ---------- clients ----------

    public async Task<IReadOnlyList<ClientDuplicate>> GetClientDuplicatesAsync(string first, string last, string email, CancellationToken ct)
    {
        var r = await ReadAsync("GetClientDuplicates", (site, token, o, c) => _client.ClientApi.GetClientDuplicates(
            new Req.ClientApi.GetClientDuplicatesOperationRequest
            { SiteId = site, Authorization = token, RequestFirstName = first, RequestLastName = last, RequestEmail = email }, o, c), ct);
        return r.ClientDuplicates ?? [];
    }

    public Task<AddClientResponse> AddClientAsync(AddClientRequest body) =>
        WriteAsync("AddClient", (site, token, o, c) => _client.ClientApi.AddClient(
            new Req.ClientApi.AddClientOperationRequest { SiteId = site, Authorization = token, Body = body }, o, c));

    public async Task<List<Visit>> GetClientVisitsAsync(string clientId, DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        return await PagedCompleteAsync<Visit>("visit", async (offset, limit) =>
        {
            var r = await ReadAsync("GetClientVisits", (site, token, o, c) => _client.ClientApi.GetClientVisits(
                new Req.ClientApi.GetClientVisitsOperationRequest
                {
                    SiteId = site,
                    Authorization = token,
                    RequestClientId = clientId,
                    RequestStartDate = start,
                    RequestEndDate = end,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, o, c), ct);
            return ((IReadOnlyList<Visit>?)r.Visits, r.PaginationResponse?.TotalResults);
        }, 10);
    }

    public Task<AddClientToClassResponse> AddClientToClassAsync(string clientId, int classId) =>
        WriteAsync("AddClientToClass", (site, token, o, c) => _client.ClassApi.AddClientToClass(
            new Req.ClassApi.AddClientToClassOperationRequest
            {
                SiteId = site,
                Authorization = token,
                Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, SendEmail = false },
            }, o, c));

    public Task<RemoveClientFromClassResponse> RemoveClientFromClassAsync(string clientId, int classId, long? visitId) =>
        WriteAsync("RemoveClientFromClass", (site, token, o, c) => _client.ClassApi.RemoveClientFromClass(
            new Req.ClassApi.RemoveClientFromClassOperationRequest
            {
                SiteId = site,
                Authorization = token,
                Body = new RemoveClientFromClassRequest
                {
                    ClientId = clientId,
                    ClassId = classId,
                    VisitId = visitId.HasValue && visitId.Value <= int.MaxValue ? (int)visitId.Value : null,
                    LateCancel = false,
                    SendEmail = false,
                },
            }, o, c));

    // ---------- appointments ----------

    public Task<AddAppointmentResponse> AddAppointmentAsync(AddAppointmentRequest body) =>
        WriteAsync("AddAppointment", (site, token, o, c) => _client.AppointmentApi.AddAppointment(
            new Req.AppointmentApi.AddAppointmentOperationRequest { SiteId = site, Authorization = token, Body = body }, o, c));

    public Task<UpdateAppointmentResponse> CancelAppointmentAsync(long appointmentId) =>
        WriteAsync("UpdateAppointment", (site, token, o, c) => _client.AppointmentApi.UpdateAppointment(
            new Req.AppointmentApi.UpdateAppointmentOperationRequest
            {
                SiteId = site,
                Authorization = token,
                Body = new UpdateAppointmentRequest { AppointmentId = appointmentId, Execute = "cancel", SendEmail = false },
            }, o, c));

    public async Task<List<Appointment>> GetClientAppointmentsAsync(string clientId, DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        return await PagedCompleteAsync<Appointment>("appointment", async (offset, limit) =>
        {
            var r = await ReadAsync("GetStaffAppointments", (site, token, o, c) => _client.AppointmentApi.GetStaffAppointments(
                new Req.AppointmentApi.GetStaffAppointmentsOperationRequest
                {
                    SiteId = site,
                    Authorization = token,
                    RequestClientId = clientId,
                    RequestStartDate = start,
                    RequestEndDate = end,
                    RequestLimit = limit,
                    RequestOffset = offset,
                }, o, c), ct);
            return ((IReadOnlyList<Appointment>?)r.Appointments, r.PaginationResponse?.TotalResults);
        }, 10);
    }

    // ---------- staff ----------

    public async Task<(List<Staff> Items, int Total)> GetAllStaffAsync(CancellationToken ct)
    {
        var (items, total, complete) = await PagedAsync<Staff>(async (offset, limit) =>
        {
            var r = await ReadAsync("GetStaff", (site, token, o, c) => _client.StaffApi.GetStaff(new Req.StaffApi.GetStaffOperationRequest
            { SiteId = site, Authorization = token, RequestLimit = limit, RequestOffset = offset }, o, c), ct);
            return ((IReadOnlyList<Staff>?)r.StaffMembers, r.PaginationResponse?.TotalResults);
        }, 50);
        if (!complete) throw new StudioException(502, "The studio's staff list is too long to read completely.");
        return (items, total);
    }
}
