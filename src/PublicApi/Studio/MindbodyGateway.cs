using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Every Mindbody call goes through here, so each one carries the configured site and a fresh staff token,
/// and every SDK failure leaves as a <see cref="StudioException"/> with a caller-safe reason.
/// </summary>
public sealed class MindbodyGateway
{
    private const int PageSize = 100;
    private const int MaxPages = 20;   // 2000 rows per read; beyond that the caller is told the list is incomplete

    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenProvider _tokens;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens,
        IOptionsMonitor<MindbodySettings> settings, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _tokens = tokens;
        _settings = settings;
        _logger = logger;
    }

    public sealed record Page<T>(List<T> Items, bool Complete, int Total);

    // ---------------------------------------------------------------- plumbing

    private async Task<T> Call<T>(Func<MindbodyPublicApiClient, string, string, Task<T>> call, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await _tokens.GetAsync(ct);
            try
            {
                return await call(_client, _settings.CurrentValue.SiteId!, token);
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                _tokens.Invalidate(token);   // expired or revoked: get a new one and send the call once more
            }
            catch (Exception ex) when (ex is not StudioException and not OperationCanceledException)
            {
                throw Translate(ex);
            }
        }
    }

    private StudioException Translate(Exception ex)
    {
        switch (ex)
        {
            case ApiException<RawError> api:
                return FromStatus(api.StatusCode, api.Error.ReadAsString(), api);
            case ResponseDeserializationException de:
                // 2xx with an unreadable body: the write may have happened. Otherwise only the detail is lost.
                _logger.LogWarning("Mindbody answered HTTP {Status} with an unreadable body", (int)de.StatusCode);
                return (int)de.StatusCode is >= 200 and < 300
                    ? new StudioException(502, "The studio service gave an answer that could not be read.", true, de)
                    : FromStatus(de.StatusCode, null, de);
            case ApiException api:
                return FromStatus(api.StatusCode, null, api);
            case SdkTimeoutException:
                return new StudioException(504, "The studio service did not answer in time.", true, ex);
            case SdkConnectionException:
                return new StudioException(502, "The studio service could not be reached.", true, ex);
            default:
                _logger.LogError(ex, "Unexpected Mindbody failure");
                return new StudioException(502, "The studio service is unavailable.", false, ex);
        }
    }

    private StudioException FromStatus(HttpStatusCode status, string? body, Exception inner)
    {
        string? code = null, message = null;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
                {
                    code = e.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                    message = e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                }
            }
            catch (JsonException) { /* a gateway may answer with HTML; keep the status only */ }
        }

        _logger.LogWarning("Mindbody refused a call: HTTP {Status} code {Code}: {Message}", (int)status, code, message);

        var s = (int)status;
        if (s == 401 || s == 403)    // our credentials or permissions, not something the caller can fix
            return new StudioException(502, "The studio service is unavailable.", false, inner);
        if (s == 429)
            return new StudioException(503, "The studio service is busy; try again shortly.", false, inner);
        if (s == 404)
            return new StudioException(404, message ?? "The studio does not have that.", false, inner);
        if (s is >= 400 and < 500)
            return new StudioException(422, message ?? "The studio cannot do that.", false, inner);
        return new StudioException(502, "The studio service failed.", s >= 500, inner);
    }

    private async Task<Page<T>> ReadAll<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> read, CancellationToken ct)
    {
        var all = new List<T>();
        var offset = 0;
        int? total = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var (items, t) = await read(PageSize, offset);
            total = t ?? total;
            var count = items?.Count ?? 0;
            if (items != null) all.AddRange(items);
            offset += count;
            if (count == 0 || (total.HasValue ? offset >= total.Value : count < PageSize))
                return new Page<T>(all, true, total ?? all.Count);
            ct.ThrowIfCancellationRequested();
        }
        return new Page<T>(all, false, total ?? all.Count);
    }

    // ---------------------------------------------------------------- reads

    public Task<Page<MindbodyPublicApi.Models.Class>> GetClasses(DateTimeOffset start, DateTimeOffset end,
        IReadOnlyList<int>? classIds, bool hideCancelled, CancellationToken ct) =>
        Call((c, site, auth) => ReadAll<MindbodyPublicApi.Models.Class>(async (limit, offset) =>
        {
            var r = await c.ClassApi.GetClasses(new()
            {
                SiteId = site, Authorization = auth,
                RequestStartDateTime = start, RequestEndDateTime = end,
                RequestClassIds = classIds, RequestHideCanceledClasses = hideCancelled,
                RequestSchedulingWindow = hideCancelled ? true : null,
                RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        }, ct), ct);

    public Task<string?> GetSiteTimeZone(CancellationToken ct) =>
        Call(async (c, site, auth) =>
            (await c.SiteApi.GetSites(new()
            {
                Authorization = auth, RequestSiteIds = int.TryParse(site, out var id) ? [id] : null,
            }, new RequestOptions { Headers = [new HeaderParam("SiteId", site)] }, ct)).Sites?.FirstOrDefault()?.TimeZone, ct);

    public Task<Page<SessionType>> GetSessionTypes(bool onlineOnly, CancellationToken ct) =>
        Call((c, site, auth) => ReadAll<SessionType>(async (limit, offset) =>
        {
            var r = await c.SiteApi.GetSessionTypes(new()
            {
                SiteId = site, Authorization = auth, RequestOnlineOnly = onlineOnly,
                RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, ct), ct);

    public Task<Page<MindbodyPublicApi.Models.Location>> GetLocations(CancellationToken ct) =>
        Call((c, site, auth) => ReadAll<MindbodyPublicApi.Models.Location>(async (limit, offset) =>
        {
            var r = await c.SiteApi.GetLocations(new()
            {
                SiteId = site, Authorization = auth, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        }, ct), ct);

    public Task<IReadOnlyList<string>> GetReferralTypes(CancellationToken ct) =>
        Call<IReadOnlyList<string>>(async (c, site, auth) =>
            (await c.ClientApi.GetClientReferralTypes(new() { SiteId = site, Authorization = auth }, cancellationToken: ct))
                .ReferralTypes ?? [], ct);

    public Task<IReadOnlyList<string>> GetRequiredClientFields(CancellationToken ct) =>
        Call<IReadOnlyList<string>>(async (c, site, auth) =>
            (await c.ClientApi.GetRequiredClientFields(new() { SiteId = site, Authorization = auth }, cancellationToken: ct))
                .RequiredClientFields ?? [], ct);

    /// <summary>The start-of-session times (as time-of-day text) a session type is offered at, whether or not a trainer is free.</summary>
    public Task<IReadOnlyList<string>> GetSessionTimeGrid(int sessionTypeId, CancellationToken ct) =>
        Call<IReadOnlyList<string>>(async (c, site, auth) =>
        {
            var r = await c.AppointmentApi.GetActiveSessionTimes(new()
            {
                SiteId = site, Authorization = auth, RequestSessionTypeIds = [sessionTypeId],
            }, cancellationToken: ct);
            var own = r.SessionTypeActiveSessionTimes?.FirstOrDefault(x => x.SessionTypeId == sessionTypeId);
            return (IReadOnlyList<string>)(own?.ActiveSessionTimes ?? []);
        }, ct);

    public Task<Page<Availability>> GetBookableItems(int sessionTypeId, DateTimeOffset start, DateTimeOffset end, CancellationToken ct) =>
        Call((c, site, auth) => ReadAll<Availability>(async (limit, offset) =>
        {
            var r = await c.AppointmentApi.GetBookableItems(new()
            {
                SiteId = site, Authorization = auth, RequestSessionTypeIds = [sessionTypeId],
                RequestStartDate = start, RequestEndDate = end, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        }, ct), ct);

    public Task<Page<MindbodyPublicApi.Models.Staff>> GetStaff(bool includeInactive, CancellationToken ct) =>
        Call((c, site, auth) => ReadAll<MindbodyPublicApi.Models.Staff>(async (limit, offset) =>
        {
            var r = await c.StaffApi.GetStaff(new()
            {
                SiteId = site, Authorization = auth, RequestIncludeInactive = includeInactive,
                RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        }, ct), ct);

    public Task<ClientWithSuspensionInfo?> FindClient(string clientId, CancellationToken ct) =>
        Call(async (c, site, auth) =>
            (await c.ClientApi.GetClients(new()
            {
                SiteId = site, Authorization = auth, RequestClientIDs = [clientId], RequestIncludeInactive = true,
            }, cancellationToken: ct)).Clients?.FirstOrDefault(x => x.Id == clientId), ct);

    public Task<Page<VisitWithWaitlistInfo>> GetClientSchedule(string clientId, DateTimeOffset start, DateTimeOffset end, CancellationToken ct) =>
        Call((c, site, auth) => ReadAll<VisitWithWaitlistInfo>(async (limit, offset) =>
        {
            var r = await c.ClientApi.GetClientSchedule(new()
            {
                SiteId = site, Authorization = auth, RequestClientId = clientId,
                RequestStartDate = start, RequestEndDate = end, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        }, ct), ct);

    public Task<Page<Appointment>> GetAppointments(string? clientId, IReadOnlyList<long>? ids, DateTimeOffset start, DateTimeOffset end, CancellationToken ct) =>
        Call((c, site, auth) => ReadAll<Appointment>(async (limit, offset) =>
        {
            var r = await c.AppointmentApi.GetStaffAppointments(new()
            {
                SiteId = site, Authorization = auth, RequestClientId = clientId, RequestAppointmentIds = ids?.Select(i => (int)i).ToList(),
                RequestStartDate = start, RequestEndDate = end, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        }, ct), ct);

    // ---------------------------------------------------------------- writes (POST: the SDK never resends them)

    /// <summary>Creates the client. When the answer is lost, looks the client up by the id we assigned.</summary>
    public async Task<string> AddClient(AddClientRequest body, CancellationToken ct)
    {
        try
        {
            var r = await Call((c, site, auth) =>
                c.ClientApi.AddClient(new() { SiteId = site, Authorization = auth, Body = body }, cancellationToken: ct), ct);
            if (r.Client?.Id is { Length: > 0 } id) return id;
            throw new StudioException(502, "The studio service did not return the new client.", true);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown || ex.Status == 422)
        {
            // Unknown outcome, or "already exists" from an earlier attempt: the id we assigned tells us whether it is there.
            var found = await TryFindClient(body.NewId, body.Email, ct);
            if (found != null) return found;
            throw;
        }
    }

    private async Task<string?> TryFindClient(string? id, string? email, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(id)) return null;
        try
        {
            var c = await FindClient(id, ct);
            // Only adopt a client that is really this shopper (same email), never one that merely shares the id.
            return c != null && string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase) ? c.Id : null;
        }
        catch (StudioException) { return null; }
    }

    public async Task<long> AddClientToClass(string clientId, int classId, DateTimeOffset classStart, CancellationToken ct)
    {
        // A place the client already holds is the answer; booking again would give them a second one.
        var held = await TryFindVisit(clientId, classId, classStart, ct);
        if (held != null) return held.Value;
        try
        {
            var r = await Call((c, site, auth) => c.ClassApi.AddClientToClass(new()
            {
                SiteId = site, Authorization = auth,
                Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, SendEmail = false },
            }, cancellationToken: ct), ct);
            if (r.Visit?.Id is { } id) return id;
            throw new StudioException(502, "The studio service did not return the booking.", true);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown || ex.Status == 422)
        {
            // Maybe it went through (lost answer) or the client already holds the place: either way the schedule knows.
            var found = await TryFindVisit(clientId, classId, classStart, ct);
            if (found != null) return found.Value;
            throw;
        }
    }

    private async Task<long?> TryFindVisit(string clientId, int classId, DateTimeOffset classStart, CancellationToken ct)
    {
        try
        {
            var page = await GetClientSchedule(clientId, classStart.AddDays(-1), classStart.AddDays(1), ct);
            return page.Items.FirstOrDefault(v => v.ClassId == classId && v.LateCancelled != true
                && v.AppointmentStatus != AppointmentStatus.Cancelled)?.Id;
        }
        catch (StudioException) { return null; }
    }

    public async Task CancelClassVisit(string clientId, int classId, long visitId, DateTimeOffset classStart, CancellationToken ct)
    {
        try
        {
            await Call((c, site, auth) => c.ClassApi.RemoveClientFromClass(new()
            {
                SiteId = site, Authorization = auth,
                Body = new RemoveClientFromClassRequest { ClientId = clientId, ClassId = classId, VisitId = (int)visitId, SendEmail = false },
            }, cancellationToken: ct), ct);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown || ex.Status == 422 || ex.Status == 404)
        {
            // Settled by re-reading: if the visit is gone the cancel is done.
            try
            {
                var page = await GetClientSchedule(clientId, classStart.AddDays(-1), classStart.AddDays(1), ct);
                var still = page.Items.Any(v => v.Id == visitId && v.LateCancelled != true
                    && v.AppointmentStatus != AppointmentStatus.Cancelled);
                if (!still) return;
            }
            catch (StudioException) { }
            throw;
        }
    }

    /// <summary>
    /// Mindbody reads a numeric UTC offset on StartDateTime ("-08:00", "+00:00") wrongly but handles the
    /// "Z" form, so the body is rewritten to the same instant in "Z" form just before it is sent.
    /// </summary>
    private static readonly RequestOptions UtcStart = new()
    {
        Hooks =
        [
            MindbodyPublicApi.Core.Hooks.SdkHook.OnRequest(async (request, _, ct) =>
            {
                if (request.Content == null) return;
                var text = await request.Content.ReadAsStringAsync(ct);
                var fixedText = System.Text.RegularExpressions.Regex.Replace(text, "\"StartDateTime\":\"([^\"]+)\"", m =>
                    DateTimeOffset.TryParse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None, out var at)
                        ? "\"StartDateTime\":\"" + at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture) + "\""
                        : m.Value);
                request.Content = new System.Net.Http.StringContent(fixedText, System.Text.Encoding.UTF8, "application/json");
            }),
        ],
    };
    public async Task<Appointment> AddAppointment(AddAppointmentRequest body, CancellationToken ct)
    {
        try
        {
            var r = await Call((c, site, auth) =>
                c.AppointmentApi.AddAppointment(new() { SiteId = site, Authorization = auth, Body = body }, UtcStart, ct), ct);
            return r.Appointment ?? throw new StudioException(502, "The studio service did not return the booking.", true);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown)
        {
            var start = body.StartDateTime ?? DateTimeOffset.UtcNow;
            try
            {
                var page = await GetAppointments(body.ClientId, null, start.AddDays(-1), start.AddDays(1), ct);
                var found = page.Items.FirstOrDefault(a => a.PartnerExternalId == body.PartnerExternalId);
                if (found != null) return found;
            }
            catch (StudioException) { }
            throw;
        }
    }

    public async Task CancelAppointment(long appointmentId, string clientId, DateTimeOffset start, CancellationToken ct)
    {
        try
        {
            await Call((c, site, auth) => c.AppointmentApi.UpdateAppointment(new()
            {
                SiteId = site, Authorization = auth,
                Body = new UpdateAppointmentRequest { AppointmentId = appointmentId, Execute = "cancel", SendEmail = false },
            }, cancellationToken: ct), ct);
        }
        catch (StudioException ex) when (ex.OutcomeUnknown || ex.Status is 404 or 422)
        {
            // Settled by re-reading: Mindbody drops a cancelled appointment from its lists, so absent or cancelled both mean done.
            try
            {
                var page = await GetAppointments(clientId, [appointmentId], start.AddDays(-1), start.AddDays(1), ct);
                var a = page.Items.FirstOrDefault(x => x.Id == appointmentId);
                if (a == null || a.Status == Status.Cancelled || a.Status == Status.LateCancelled) return;
            }
            catch (StudioException) { }
            throw;
        }
    }
}