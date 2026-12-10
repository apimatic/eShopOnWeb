using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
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
/// The only place that talks to Mindbody. Every call carries the configured site id and the studio staff
/// token, runs under the caller's budget token, and failures leave as <see cref="StudioException"/>.
/// </summary>
public sealed class MindbodyGateway
{
    public const int PAGE_SIZE = 100;
    public const int MAX_PAGES = 20;

    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(6);
    private static readonly RequestOptions ReadOptions = new() { Timeout = AttemptTimeout, MaxRetries = 1 };
    private static readonly RequestOptions WriteOptions = new() { Timeout = AttemptTimeout, MaxRetries = 0 };

    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenProvider _tokens;
    private readonly MindbodySettings _settings;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens, MindbodySettings settings,
        ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _tokens = tokens;
        _settings = settings;
        _logger = logger;
    }

    private string Site => _settings.SiteId!;

    /// <summary>
    /// Date-only query parameters are sent as noon of the site-local day with the site's offset: whether the
    /// provider reads the date in the site zone or in UTC, it is the same calendar day.
    /// </summary>
    internal static DateTimeOffset Day(DateTimeOffset siteLocalDay) =>
        new(siteLocalDay.DateTime.Date.AddHours(12), siteLocalDay.Offset);

    /// <summary>
    /// AddAppointment stores the UTC clock of the instant it is sent as the site's wall clock (the offset is not
    /// converted), so a site-local start is sent as its wall clock with a zero offset.
    /// </summary>
    internal static DateTimeOffset Wire(DateTimeOffset siteLocal) => new(siteLocal.DateTime, TimeSpan.Zero);

    // ---- plumbing -------------------------------------------------------------------------------------

    private async Task<T> Call<T>(string op, bool write, Func<string, RequestOptions, Task<T>> call, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await _tokens.GetAsync(ct);
            try
            {
                return await call(token, write ? WriteOptions : ReadOptions);
            }
            catch (ApiException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                                          && attempt == 0 && !write)
            {
                // The token may have been revoked; drop it and try once with a fresh one.
                await _tokens.InvalidateAsync(token, ct);
            }
            catch (ApiException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized)
            {
                await _tokens.InvalidateAsync(token, ct);
                throw Translate(op, write, ex);
            }
            catch (SdkException ex)
            {
                throw Translate(op, write, ex);
            }
        }
    }

    private StudioException Translate(string op, bool write, SdkException ex)
    {
        switch (ex)
        {
            case ApiException api:
                var status = (int)api.StatusCode;
                var reason = ReadReason(api);
                _logger.LogWarning("Mindbody {Operation} answered HTTP {Status} {Code}", op, status, reason.Code);
                if (status is 401 or 403 && (reason.Code is null || !write))
                    return new StudioException(503, "The studio system rejected this application's credentials.", write, ex);
                if (status is >= 200 and < 300)
                    return new StudioException(502, "The studio system's reply could not be read.", write, ex);
                if (status is >= 400 and < 500)
                    return new StudioException(422, reason.Message ?? "The studio system refused the request.", write, ex);
                return new StudioException(502, "The studio system failed to process the request.", write, ex);
            case SdkTimeoutException:
                _logger.LogWarning("Mindbody {Operation} timed out", op);
                return new StudioException(504, "The studio system did not answer in time.", write, ex);
            case SdkConnectionException:
                _logger.LogWarning("Mindbody {Operation} connection failed", op);
                return new StudioException(503, "The studio system is not reachable right now.", write, ex);
            default:
                _logger.LogError("Mindbody {Operation} failed: {Kind}", op, ex.GetType().Name);
                return new StudioException(503, "The studio system is not available right now.", write, ex);
        }
    }

    private static (string? Code, string? Message) ReadReason(ApiException ex)
    {
        try
        {
            if (ex is ApiException<RawError> raw)
            {
                using var doc = JsonDocument.Parse(raw.Error.ReadAsBytes());
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
                {
                    var code = e.TryGetProperty("Code", out var c) ? c.ToString() : null;
                    var msg = e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String
                        ? m.GetString()
                        : null;
                    return (code, msg);
                }
            }
        }
        catch (JsonException)
        {
        }
        return (null, null);
    }

    /// <summary>Walks a paged list to its end. Returns what was read and whether it was cut short.</summary>
    private static async Task<(List<T> Items, bool Truncated)> ReadAll<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Rows, PaginationResponse? Page)>> fetch, CancellationToken ct)
    {
        var items = new List<T>();
        var offset = 0;
        for (var page = 0; page < MAX_PAGES; page++)
        {
            ct.ThrowIfCancellationRequested();
            var (rows, p) = await fetch(PAGE_SIZE, offset);
            var count = rows?.Count ?? 0;
            if (rows is not null) items.AddRange(rows);
            if (count == 0) return (items, false);
            offset += count;
            if (p?.TotalResults is { } total && offset >= total) return (items, false);
            if (p?.TotalResults is null && count < PAGE_SIZE) return (items, false);
        }
        return (items, true);
    }

    /// <summary>Same, for lists that must be complete (they validate writes): incomplete is an error.</summary>
    private static async Task<List<T>> ReadComplete<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Rows, PaginationResponse? Page)>> fetch, CancellationToken ct)
    {
        var (items, truncated) = await ReadAll(fetch, ct);
        if (truncated) throw new StudioException(503, "The studio's data is too large to read completely right now.");
        return items;
    }

    // ---- site / reference data ------------------------------------------------------------------------

    public async Task<string?> GetSiteTimeZoneId(CancellationToken ct)
    {
        // GetSites has no SiteId member, but the studio login's token is only honoured with the siteId header.
        var r = await Call("GetSites", false, (tok, ro) => _client.SiteApi.GetSites(new GetSitesOperationRequest
        {
            Authorization = tok,
            RequestSiteIds = [int.Parse(Site)]
        }, new RequestOptions { Timeout = ro.Timeout, MaxRetries = ro.MaxRetries, Headers = [new HeaderParam("siteId", Site)] }, ct), ct);
        return r.Sites?.FirstOrDefault(s => s.Id == int.Parse(Site))?.TimeZone;
    }

    public Task<List<Location>> GetLocations(CancellationToken ct) =>
        ReadComplete<Location>((limit, offset) => Page(Call("GetLocations", false, async (tok, ro) =>
        {
            var r = await _client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = Site, Authorization = tok, RequestLimit = limit, RequestOffset = offset
            }, ro, ct);
            return ((IReadOnlyList<Location>?)r.Locations, r.PaginationResponse);
        }, ct)), ct);

    public Task<List<SessionType>> GetSessionTypes(CancellationToken ct) =>
        ReadComplete<SessionType>((limit, offset) => Page(Call("GetSessionTypes", false, async (tok, ro) =>
        {
            var r = await _client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = Site, Authorization = tok, RequestLimit = limit, RequestOffset = offset,
                RequestOnlineOnly = true
            }, ro, ct);
            return ((IReadOnlyList<SessionType>?)r.SessionTypes, r.PaginationResponse);
        }, ct)), ct);

    public async Task<IReadOnlyList<string>> GetReferralTypes(CancellationToken ct)
    {
        var r = await Call("GetClientReferralTypes", false, (tok, ro) => _client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = Site, Authorization = tok }, ro, ct), ct);
        return r.ReferralTypes ?? [];
    }

    public async Task<IReadOnlyList<string>> GetRequiredClientFields(CancellationToken ct)
    {
        var r = await Call("GetRequiredClientFields", false, (tok, ro) => _client.ClientApi.GetRequiredClientFields(
            new GetRequiredClientFieldsRequest { SiteId = Site, Authorization = tok }, ro, ct), ct);
        return r.RequiredClientFields ?? [];
    }

    private static async Task<(IReadOnlyList<T>? Rows, PaginationResponse? Page)> Page<T>(
        Task<(IReadOnlyList<T>?, PaginationResponse?)> task) => await task;

    // ---- clients --------------------------------------------------------------------------------------

    public async Task<ClientWithSuspensionInfo?> FindClient(string clientId, CancellationToken ct)
    {
        var r = await Call("GetClients", false, (tok, ro) => _client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = Site, Authorization = tok, RequestClientIDs = [clientId], RequestIncludeInactive = true,
            RequestLimit = 20
        }, ro, ct), ct);
        return r.Clients?.FirstOrDefault(c => c.Id == clientId);
    }

    public async Task<string?> AddClient(AddClientRequest body, CancellationToken ct)
    {
        var r = await Call("AddClient", true, (tok, ro) => _client.ClientApi.AddClient(new AddClientOperationRequest
        {
            SiteId = Site, Authorization = tok, Body = body
        }, ro, ct), ct);
        return r.Client?.Id;
    }

    // ---- classes --------------------------------------------------------------------------------------

    public Task<(List<Class> Items, bool Truncated)> GetClasses(DateTimeOffset start, DateTimeOffset end,
        bool schedulingWindow, IReadOnlyList<int>? classIds, CancellationToken ct) =>
        ReadAll<Class>((limit, offset) => Page(Call("GetClasses", false, async (tok, ro) =>
        {
            var r = await _client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = Site, Authorization = tok, RequestLimit = limit, RequestOffset = offset,
                RequestStartDateTime = Day(start), RequestEndDateTime = Day(end), RequestHideCanceledClasses = true,
                RequestSchedulingWindow = schedulingWindow ? true : null, RequestClassIds = classIds
            }, ro, ct);
            return ((IReadOnlyList<Class>?)r.Classes, r.PaginationResponse);
        }, ct)), ct);

    /// <summary>
    /// The client's own visits in a date range. Read per client (not per class) so other shoppers' records are
    /// never fetched, and because the class-level read cannot be parsed on every host.
    /// </summary>
    public Task<List<Visit>> GetClientVisits(string clientId, DateTimeOffset start, DateTimeOffset end, CancellationToken ct) =>
        ReadComplete<Visit>((limit, offset) => Page(Call("GetClientVisits", false, async (tok, ro) =>
        {
            var r = await _client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = Site, Authorization = tok, RequestClientId = clientId, RequestLimit = limit,
                RequestOffset = offset, RequestStartDate = Day(start), RequestEndDate = Day(end)
            }, ro, ct);
            return ((IReadOnlyList<Visit>?)r.Visits, r.PaginationResponse);
        }, ct)), ct);

    public async Task<AddClientToClassVisit?> AddClientToClass(string clientId, int classId, CancellationToken ct)
    {
        var r = await Call("AddClientToClass", true, (tok, ro) => _client.ClassApi.AddClientToClass(
            new AddClientToClassOperationRequest
            {
                SiteId = Site, Authorization = tok,
                Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, BookAsDropIn = true }
            }, ro, ct), ct);
        return r.Visit;
    }

    public Task RemoveClientFromClass(string clientId, int classId, int? visitId, CancellationToken ct) =>
        Call("RemoveClientFromClass", true, async (tok, ro) =>
        {
            await _client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
            {
                SiteId = Site, Authorization = tok,
                Body = new RemoveClientFromClassRequest { ClientId = clientId, ClassId = classId, VisitId = visitId }
            }, ro, ct);
            return 0;
        }, ct);

    // ---- appointments ---------------------------------------------------------------------------------

    public async Task<IReadOnlyList<SessionTypeActiveSessionTimes>> GetActiveSessionTimes(int sessionTypeId, CancellationToken ct)
    {
        var r = await Call("GetActiveSessionTimes", false, (tok, ro) => _client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = Site, Authorization = tok, RequestSessionTypeIds = [sessionTypeId]
            }, ro, ct), ct);
        return r.SessionTypeActiveSessionTimes ?? [];
    }

    public Task<List<Availability>> GetBookableItems(int sessionTypeId, int locationId, long? staffId,
        DateTimeOffset start, DateTimeOffset end, CancellationToken ct) =>
        ReadComplete<Availability>((limit, offset) => Page(Call("GetBookableItems", false, async (tok, ro) =>
        {
            var r = await _client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = Site, Authorization = tok, RequestLimit = limit, RequestOffset = offset,
                RequestSessionTypeIds = [sessionTypeId], RequestLocationIds = [locationId],
                RequestStaffIds = staffId is { } s ? [s] : null, RequestStartDate = Day(start), RequestEndDate = Day(end)
            }, ro, ct);
            return ((IReadOnlyList<Availability>?)r.Availabilities, r.PaginationResponse);
        }, ct)), ct);

    public Task<List<Appointment>> GetStaffAppointments(string? clientId, IReadOnlyList<long>? ids,
        DateTimeOffset start, DateTimeOffset end, CancellationToken ct) =>
        ReadComplete<Appointment>((limit, offset) => Page(Call("GetStaffAppointments", false, async (tok, ro) =>
        {
            var r = await _client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = Site, Authorization = tok, RequestLimit = limit, RequestOffset = offset,
                RequestClientId = clientId, RequestAppointmentIds = ids?.Select(i => (int)i).ToList(),
                RequestStartDate = Day(start), RequestEndDate = Day(end)
            }, ro, ct);
            return ((IReadOnlyList<Appointment>?)r.Appointments, r.PaginationResponse);
        }, ct)), ct);

    public async Task<Appointment?> AddAppointment(AddAppointmentRequest body, CancellationToken ct)
    {
        var r = await Call("AddAppointment", true, (tok, ro) => _client.AppointmentApi.AddAppointment(
            new AddAppointmentOperationRequest { SiteId = Site, Authorization = tok, Body = body }, ro, ct), ct);
        return r.Appointment;
    }

    public Task CancelAppointment(long appointmentId, CancellationToken ct) =>
        Call("UpdateAppointment", true, async (tok, ro) =>
        {
            await _client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
            {
                SiteId = Site, Authorization = tok,
                Body = new UpdateAppointmentRequest { AppointmentId = appointmentId, Execute = "cancel" }
            }, ro, ct);
            return 0;
        }, ct);

    // ---- staff ----------------------------------------------------------------------------------------

    public Task<(List<Staff> Items, bool Truncated)> GetStaff(CancellationToken ct) =>
        ReadAll<Staff>((limit, offset) => Page(Call("GetStaff", false, async (tok, ro) =>
        {
            var r = await _client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = Site, Authorization = tok, RequestLimit = limit, RequestOffset = offset,
                RequestIncludeInactive = true
            }, ro, ct);
            return ((IReadOnlyList<Staff>?)r.StaffMembers, r.PaginationResponse);
        }, ct)), ct);
}
