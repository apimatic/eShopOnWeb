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
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The one place that talks to the Mindbody SDK: attaches site id and staff token, pages, caches slow-changing
/// reference data, and turns every SDK failure into a <see cref="StudioException"/> with a caller-safe reason.
/// </summary>
public sealed class MindbodyGateway
{
    private const int PageSize = 100;
    private const int MaxPages = 50;
    private static readonly TimeSpan ReferenceTtl = TimeSpan.FromHours(1);

    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenProvider _tokens;
    private readonly IOptionsMonitor<MindbodyOptions> _options;
    private readonly IMemoryCache _cache;
    private readonly TimeProvider _time;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens,
        IOptionsMonitor<MindbodyOptions> options, IMemoryCache cache, TimeProvider time, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _tokens = tokens;
        _options = options;
        _cache = cache;
        _time = time;
        _logger = logger;
    }

    // Sent with calls that must carry no user token: the default empty Authorization header is removed.
    private static readonly RequestOptions NoUserToken = new() { Headers = new[] { new HeaderParam("Authorization", null) } };

    private string Site => _options.CurrentValue.SiteId!;

    // ------------------------------------------------------------------ reference data (cached, TTL re-read)

    public async Task<SiteClock> GetClockAsync(CancellationToken ct)
    {
        var key = "studio:tz:" + Site;
        if (!_cache.TryGetValue(key, out TimeZoneInfo? zone) || zone is null)
        {
            var id = await RunAsync(async _ =>
            {
                // Sites is a site-less call: the user token must not be sent with it.
                var r = await _client.SiteApi.GetSites(
                    new GetSitesOperationRequest { RequestSiteIds = new[] { int.Parse(Site, System.Globalization.CultureInfo.InvariantCulture) } },
                    new RequestOptions { Headers = new[] { new HeaderParam("Authorization", null) } }, ct);
                return r.Sites?.FirstOrDefault()?.TimeZone;
            }, ct, write: false, usesToken: false);
            if (string.IsNullOrWhiteSpace(id))
                throw new StudioException(502, "The studio's time zone is not available.");
            try
            {
                zone = TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                _logger.LogError("Studio time zone {TimeZone} is unknown on this host", id);
                throw new StudioException(502, "The studio's time zone is not available.", ex);
            }
            _cache.Set(key, zone, ReferenceTtl);
        }
        return new SiteClock(zone, _time);
    }

    public Task<IReadOnlyList<Location>> GetLocationsAsync(CancellationToken ct) =>
        Cached("studio:locations:" + Site, async () =>
        {
            var (items, _) = await PageAsync<Location>(async (o, l) =>
            {
                var r = await Auth(tok => _client.SiteApi.GetLocations(new GetLocationsOperationRequest
                { SiteId = Site, Authorization = tok, RequestLimit = l, RequestOffset = o }, cancellationToken: ct), ct);
                return (r.Locations, r.PaginationResponse);
            });
            return (IReadOnlyList<Location>)items;
        });

    public Task<IReadOnlyList<SessionType>> GetSessionTypesAsync(bool onlineOnly, CancellationToken ct) =>
        Cached("studio:sessiontypes:" + Site + (onlineOnly ? ":online" : ""), async () =>
        {
            var (items, _) = await PageAsync<SessionType>(async (o, l) =>
            {
                var r = await Auth(tok => _client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
                { SiteId = Site, Authorization = tok, RequestOnlineOnly = onlineOnly ? true : null, RequestLimit = l, RequestOffset = o }, cancellationToken: ct), ct);
                return (r.SessionTypes, r.PaginationResponse);
            });
            return (IReadOnlyList<SessionType>)items;
        });

    public Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct) =>
        Cached("studio:referrals:" + Site, async () =>
        {
            var r = await Auth(tok => _client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
            { SiteId = Site, Authorization = tok }, cancellationToken: ct), ct);
            return (IReadOnlyList<string>)(r.ReferralTypes ?? new List<string>());
        });

    public Task<IReadOnlyList<string>> GetActiveSessionTimesAsync(int sessionTypeId, CancellationToken ct) =>
        Cached("studio:sessiontimes:" + Site + ":" + sessionTypeId, async () =>
        {
            var r = await Auth(tok => _client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
            { SiteId = Site, Authorization = tok, RequestSessionTypeIds = new[] { sessionTypeId } }, cancellationToken: ct), ct);
            var times = r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes
                        ?? new List<string>();
            return (IReadOnlyList<string>)times;
        });

    private async Task<IReadOnlyList<T>> Cached<T>(string key, Func<Task<IReadOnlyList<T>>> load)
    {
        if (_cache.TryGetValue(key, out IReadOnlyList<T>? hit) && hit is not null)
            return hit;
        // A failure is never cached; the next request reads again.
        var value = await load();
        _cache.Set(key, value, ReferenceTtl);
        return value;
    }

    // ------------------------------------------------------------------ classes

    /// <summary>Classes whose date is within [from, to] (site-local days), every page up to a cap.</summary>
    public Task<(List<MindbodyPublicApi.Models.Class> Items, bool Truncated)> GetClassesAsync(
        SiteClock clock, DateOnly from, DateOnly to, IReadOnlyList<int>? classIds, CancellationToken ct)
    {
        // Mindbody compares the DATE of the instants it is sent, in the site's zone: send site-local midnights.
        var start = clock.StartOfDay(from);
        var end = clock.StartOfDay(to.AddDays(1));
        return PageAsync<MindbodyPublicApi.Models.Class>(async (o, l) =>
        {
            var r = await Auth(tok => _client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = Site,
                Authorization = tok,
                RequestStartDateTime = start,
                RequestEndDateTime = end,
                RequestClassIds = classIds,
                RequestHideCanceledClasses = true,
                RequestLimit = l,
                RequestOffset = o
            }, cancellationToken: ct), ct);
            return (r.Classes, r.PaginationResponse);
        });
    }

    // ------------------------------------------------------------------ appointments

    public async Task<List<Availability>> GetBookableItemsAsync(SiteClock clock, int sessionTypeId, int? locationId, DateOnly day, CancellationToken ct)
    {
        var (items, _) = await PageAsync<Availability>(async (o, l) =>
        {
            var r = await Auth(tok => _client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = Site,
                Authorization = tok,
                RequestSessionTypeIds = new[] { sessionTypeId },
                RequestLocationIds = locationId is null ? null : new[] { locationId.Value },
                RequestStartDate = clock.StartOfDay(day),
                RequestEndDate = clock.StartOfDay(day),
                RequestLimit = l,
                RequestOffset = o
            }, cancellationToken: ct), ct);
            return (r.Availabilities, r.PaginationResponse);
        });
        return items;
    }

    public async Task<List<Appointment>> GetAppointmentsAsync(SiteClock clock, string clientId, IReadOnlyList<int>? ids,
        DateOnly from, DateOnly to, CancellationToken ct)
    {
        var (items, _) = await PageAsync<Appointment>(async (o, l) =>
        {
            var r = await Auth(tok => _client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = Site,
                Authorization = tok,
                RequestClientId = clientId,
                RequestAppointmentIds = ids,
                RequestStartDate = clock.StartOfDay(from),
                RequestEndDate = clock.StartOfDay(to),
                RequestLimit = l,
                RequestOffset = o
            }, cancellationToken: ct), ct);
            return (r.Appointments, r.PaginationResponse);
        });
        return items;
    }

    public async Task<Appointment> AddAppointmentAsync(string clientId, int locationId, int sessionTypeId, long staffId,
        DateTimeOffset start, CancellationToken ct)
    {
        // Booked as the client themselves (consumer mode): the studio refuses this call with the staff token.
        var r = await RunAsync(_ => _client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
            {
                SiteId = Site,
                Body = new AddAppointmentRequest
                {
                    ClientId = clientId,
                    LocationId = locationId,
                    SessionTypeId = sessionTypeId,
                    StaffId = staffId,
                    // The studio reads the digits of the instant it is sent (in UTC) as the studio's own wall-clock time.
                    StartDateTime = new DateTimeOffset(start.DateTime, TimeSpan.Zero),
                    ApplyPayment = false
                }
            }, NoUserToken, ct), ct, write: true, usesToken: false);
        return r.Appointment ?? throw new StudioWriteException(502, "The studio did not confirm the appointment.", true);
    }

    public async Task CancelAppointmentAsync(long appointmentId, CancellationToken ct)
    {
        await Auth(tok => _client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
        {
            SiteId = Site,
            Authorization = tok,
            Body = new UpdateAppointmentRequest { AppointmentId = appointmentId, Execute = "cancel" }
        }, cancellationToken: ct), ct, write: true);
    }

    // ------------------------------------------------------------------ clients and visits

    public async Task<List<ClientWithSuspensionInfo>> FindClientsAsync(string searchText, CancellationToken ct)
    {
        var (items, _) = await PageAsync<ClientWithSuspensionInfo>(async (o, l) =>
        {
            var r = await Auth(tok => _client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                SiteId = Site,
                Authorization = tok,
                RequestSearchText = searchText,
                RequestIncludeInactive = true,
                RequestLimit = l,
                RequestOffset = o
            }, cancellationToken: ct), ct);
            return (r.Clients, r.PaginationResponse);
        });
        return items;
    }

    public async Task<MindbodyPublicApi.Models.Client> AddClientAsync(AddClientRequest body, CancellationToken ct)
    {
        // A shopper registering themselves is a consumer-mode call: the studio refuses it when it carries the
        // staff token, so no user token is sent (the required consumer-mode fields are all collected by the caller).
        var r = await RunAsync(_ => _client.ClientApi.AddClient(new AddClientOperationRequest
            { SiteId = Site, Body = body },
            NoUserToken, ct),
            ct, write: true, usesToken: false);
        if (r.Client?.Id is null)
        {
            // Nothing usable came back: the client may or may not exist, so the caller must reconcile.
            throw new StudioWriteException(502, "The studio did not confirm the client record.", true);
        }
        return r.Client;
    }

    public async Task<List<Visit>> GetVisitsAsync(SiteClock clock, string clientId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var (items, _) = await PageAsync<Visit>(async (o, l) =>
        {
            var r = await Auth(tok => _client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = Site,
                Authorization = tok,
                RequestClientId = clientId,
                RequestStartDate = clock.StartOfDay(from),
                RequestEndDate = clock.StartOfDay(to),
                RequestLimit = l,
                RequestOffset = o
            }, cancellationToken: ct), ct);
            return (r.Visits, r.PaginationResponse);
        });
        return items;
    }

    public async Task<AddClientToClassVisit> AddToClassAsync(string clientId, int classId, CancellationToken ct)
    {
        var r = await Auth(tok => _client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
        {
            SiteId = Site,
            Authorization = tok,
            Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId }
        }, cancellationToken: ct), ct, write: true);
        return r.Visit ?? throw new StudioWriteException(502, "The studio did not confirm the booking.", true);
    }

    public async Task RemoveFromClassAsync(string clientId, int classId, int visitId, CancellationToken ct)
    {
        await Auth(tok => _client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
        {
            SiteId = Site,
            Authorization = tok,
            Body = new RemoveClientFromClassRequest { ClientId = clientId, ClassId = classId, VisitId = visitId }
        }, cancellationToken: ct), ct, write: true);
    }

    // ------------------------------------------------------------------ staff

    public Task<(List<Staff> Items, bool Truncated)> GetStaffAsync(CancellationToken ct) =>
        PageAsync<Staff>(async (o, l) =>
        {
            var r = await Auth(tok => _client.StaffApi.GetStaff(new GetStaffOperationRequest
            { SiteId = Site, Authorization = tok, RequestLimit = l, RequestOffset = o }, cancellationToken: ct), ct);
            return (r.StaffMembers, r.PaginationResponse);
        });

    // ------------------------------------------------------------------ plumbing

    private static async Task<(List<T> Items, bool Truncated)> PageAsync<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, PaginationResponse? Pagination)>> fetch)
    {
        var all = new List<T>();
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var (items, pagination) = await fetch(offset, PageSize);
            var count = items?.Count ?? 0;
            if (count > 0) all.AddRange(items!);
            offset += count;
            if (count == 0) return (all, false);
            if (pagination?.TotalResults is int total)
            {
                if (offset >= total) return (all, false);
            }
            else if (count < PageSize)
            {
                return (all, false);
            }
        }
        // Stopped at the page cap with more to read: the caller is told the result is partial.
        return (all, true);
    }

    private Task<T> Auth<T>(Func<string, Task<T>> call, CancellationToken ct, bool write = false) =>
        RunAsync(call, ct, write, usesToken: true);

    /// <summary>Runs a call with the staff token; a rejected token is replaced once, then the call is repeated.</summary>
    private async Task<T> RunAsync<T>(Func<string, Task<T>> call, CancellationToken ct, bool write, bool usesToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = "";
            try
            {
                if (usesToken) token = await _tokens.GetTokenAsync(ct);
                return await call(token);
            }
            catch (ApiException<RawError> ex) when (usesToken && attempt == 0
                && ex.StatusCode == HttpStatusCode.Unauthorized && ErrorBody(ex.Error).Code == "DeniedAccess")
            {
                // The studio no longer accepts our staff token (expired, revoked): nothing was done; get a new one.
                _logger.LogWarning("Studio rejected the staff token; issuing a new one");
                await _tokens.InvalidateAsync(token, ct);
            }
            catch (SdkException ex)
            {
                throw Translate(ex, write);
            }
        }
    }

    private static (string? Code, string? Message) ErrorBody(RawError error)
    {
        try
        {
            using var doc = JsonDocument.Parse(error.ReadAsString());
            if (doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
            {
                var code = e.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                var msg = e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                return (code, msg);
            }
        }
        catch (JsonException) { }
        return (null, null);
    }

    /// <summary>The one ladder that turns an SDK failure into an outcome for the caller.</summary>
    private StudioException Translate(SdkException ex, bool write)
    {
        switch (ex)
        {
            case ApiException<RawError> api:
                var status = (int)api.StatusCode;
                var (code, message) = ErrorBody(api.Error);
                _logger.LogWarning("Studio call failed: {Method} status {Status} code {Code}", api.Method, status, code);
                if (status is 401 or 403 or 408 or 425 or 429 || status >= 500)
                {
                    // Our credentials, our quota or the studio itself: not something the caller can fix.
                    return new StudioWriteException(status == 429 ? 503 : 502, "The studio service is temporarily unavailable.",
                        write && status >= 500, ex);
                }
                var reason = string.IsNullOrWhiteSpace(message) ? "The studio refused the request." : message!;
                var mapped = code == "PaymentRequired" ? 402 : status == 404 ? 404 : status == 409 ? 409 : 422;
                return new StudioWriteException(mapped, reason, false, ex);
            case ResponseDeserializationException rde:
                _logger.LogError("Studio returned an unreadable response ({Status})", rde.StatusCode);
                var okStatus = (int)rde.StatusCode is >= 200 and < 300;
                return new StudioWriteException(502, "The studio service returned a response that could not be processed.",
                    write && okStatus, ex);
            case SdkTimeoutException:
                return new StudioWriteException(504, "The studio service did not answer in time.", write, ex);
            case SdkConnectionException:
                return new StudioWriteException(503, "The studio service is unreachable.", write, ex);
            default:
                _logger.LogError(ex, "Studio call failed");
                return new StudioWriteException(502, "The studio service is temporarily unavailable.", false, ex);
        }
    }
}
