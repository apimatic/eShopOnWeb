using System;
using System.Collections.Generic;
using System.Linq;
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
/// Every call this application makes to Mindbody. It adds the site id and the staff token to each call,
/// pages through lists, and turns the SDK's failures into <see cref="StudioException"/>s:
/// a 4xx about the request is the caller's to fix, credentials/quota/5xx/transport are ours.
/// </summary>
public class MindbodyGateway
{
    public const int PageSize = 100;
    public const int MaxPages = 50;

    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly StaffTokenProvider _tokens;

    public MindbodyGateway(MindbodyPublicApiClient client, MindbodySettings settings, StaffTokenProvider tokens,
        ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _tokens = tokens;
        _settings = settings;
        _logger = logger;
    }

    private string Site => _settings.SiteId;

    // ---------- plumbing ----------

    private async Task<T> Call<T>(Func<string, Task<T>> call, bool write, string operation, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await _tokens.GetTokenAsync(ct);
            try
            {
                return await call(token);
            }
            catch (ApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Unauthorized && attempt == 0)
            {
                // Nothing was done under a rejected token: drop it and send once more with a new one.
                _tokens.Invalidate(token);
            }
            catch (Exception ex) when (ex is SdkException)
            {
                throw Translate(ex, write, operation);
            }
        }
    }

    private StudioException Translate(Exception ex, bool write, string operation)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
                _logger.LogWarning("Mindbody {Operation}: unreadable response (status {Status})", operation, (int)rde.StatusCode);
                return (int)rde.StatusCode is >= 200 and < 300 && write
                    ? new UnknownOutcomeException("The studio's answer could not be read.", ex)
                    : new StudioException(502, "The studio service returned an answer that could not be processed.", ex);
            case ApiException<RawError> api:
            {
                var status = (int)api.StatusCode;
                string? code = null, message = null;
                try
                {
                    using var doc = JsonDocument.Parse(api.Error.ReadAsString());
                    if (doc.RootElement.TryGetProperty("Error", out var e))
                    {
                        if (e.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String) code = c.GetString();
                        if (e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String) message = m.GetString();
                    }
                }
                catch (JsonException) { }
                _logger.LogWarning("Mindbody {Operation} refused: status {Status}, code {Code}", operation, status, code);
                if (status is 401 or 403)
                    return new StudioException(502, "The studio service refused this application's credentials.", ex);
                if (status == 429)
                    return new StudioException(503, "The studio service is busy; try again shortly.", ex);
                if (status is >= 400 and < 500)
                    return new MindbodyRefusalException(status, code, string.IsNullOrWhiteSpace(message) ? "The studio could not carry out the request." : message!, ex);
                return write
                    ? new UnknownOutcomeException("The studio service failed while handling the request.", ex)
                    : new StudioException(502, "The studio service failed.", ex);
            }
            case ApiException api:
                _logger.LogWarning("Mindbody {Operation} failed: status {Status}", operation, (int)api.StatusCode);
                return write && (int)api.StatusCode >= 500
                    ? new UnknownOutcomeException("The studio service failed while handling the request.", ex)
                    : new StudioException(502, "The studio service failed.", ex);
            case SdkTimeoutException:
                _logger.LogWarning("Mindbody {Operation}: no answer in time", operation);
                return write
                    ? new UnknownOutcomeException("The studio service did not answer in time.", ex)
                    : new StudioException(504, "The studio service did not answer in time.", ex);
            case SdkConnectionException:
                _logger.LogWarning("Mindbody {Operation}: connection failed", operation);
                return write
                    ? new UnknownOutcomeException("The studio service could not be reached reliably.", ex)
                    : new StudioException(502, "The studio service could not be reached.", ex);
            default:
                _logger.LogError(ex, "Mindbody {Operation}: unexpected SDK failure", operation);
                return new StudioException(502, "The studio service is unavailable.", ex);
        }
    }

    private static async Task<(List<T> Items, bool Truncated, int? Total)> Paged<T>(
        Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> fetch)
    {
        var all = new List<T>();
        int? total = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var (items, t) = await fetch(all.Count, PageSize);
            total ??= t;
            if (items is null || items.Count == 0) return (all, false, total);
            all.AddRange(items);
            if (total is not null && all.Count >= total) return (all, false, total);
            if (total is null && items.Count < PageSize) return (all, false, null);
        }
        return (all, true, total);
    }

    // ---------- reads ----------

    /// <summary>GetSites does not send the site id itself; without it the staff token is refused for the site.</summary>
    public async Task<string?> GetSiteTimeZoneIdAsync(CancellationToken ct)
    {
        var siteId = int.TryParse(Site, out var id) ? id : (int?)null;
        var response = await Call(token => _client.SiteApi.GetSites(
            new GetSitesOperationRequest
            {
                Authorization = token,
                RequestSiteIds = siteId is null ? null : [siteId.Value],
            },
            new RequestOptions { Headers = [new HeaderParam("siteId", Site)] }, ct), false, "GetSites", ct);
        var site = response.Sites?.FirstOrDefault(s => siteId is null || s.Id == siteId) ?? response.Sites?.FirstOrDefault();
        return site?.TimeZone;
    }

    public async Task<List<Location>> GetLocationsAsync(CancellationToken ct)
    {
        var (items, _, _) = await Paged<Location>((offset, limit) => Call(async token =>
        {
            var r = await _client.SiteApi.GetLocations(new GetLocationsOperationRequest
            { SiteId = Site, Authorization = token, RequestLimit = limit, RequestOffset = offset }, cancellationToken: ct);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        }, false, "GetLocations", ct));
        return items;
    }

    public async Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct)
    {
        var r = await Call(token => _client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = Site, Authorization = token }, cancellationToken: ct),
            false, "GetClientReferralTypes", ct);
        return r.ReferralTypes ?? [];
    }

    public async Task<IReadOnlyList<string>> GetRequiredClientFieldsAsync(CancellationToken ct)
    {
        var r = await Call(token => _client.ClientApi.GetRequiredClientFields(
            new GetRequiredClientFieldsRequest { SiteId = Site, Authorization = token }, cancellationToken: ct),
            false, "GetRequiredClientFields", ct);
        return r.RequiredClientFields ?? [];
    }

    public async Task<(List<SessionType> Items, bool Truncated)> GetSessionTypesAsync(CancellationToken ct)
    {
        var (items, truncated, _) = await Paged<SessionType>((offset, limit) => Call(async token =>
        {
            var r = await _client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            { SiteId = Site, Authorization = token, RequestLimit = limit, RequestOffset = offset },
                cancellationToken: ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, false, "GetSessionTypes", ct));
        return (items, truncated);
    }

    /// <summary>Classes whose site-local date is within [start, end] (instants: site-local midnights).</summary>
    public async Task<(List<Class> Items, bool Truncated)> GetClassesAsync(
        DateTimeOffset start, DateTimeOffset end, IReadOnlyList<int>? classIds, CancellationToken ct)
    {
        var (items, truncated, _) = await Paged<Class>((offset, limit) => Call(async token =>
        {
            var r = await _client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                RequestStartDateTime = start,
                RequestEndDateTime = end,
                RequestClassIds = classIds,
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        }, false, "GetClasses", ct));
        return (items, truncated);
    }

    public async Task<IReadOnlyList<string>> GetActiveSessionTimesAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await Call(token => _client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        { SiteId = Site, Authorization = token, RequestSessionTypeIds = [sessionTypeId] }, cancellationToken: ct),
            false, "GetActiveSessionTimes", ct);
        var perType = r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes;
        return perType ?? r.ActiveSessionTimes ?? [];
    }

    public async Task<(List<Availability> Items, bool Truncated)> GetBookableItemsAsync(
        int sessionTypeId, DateTimeOffset dayStart, DateTimeOffset dayEnd, CancellationToken ct)
    {
        var (items, truncated, _) = await Paged<Availability>((offset, limit) => Call(async token =>
        {
            var r = await _client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                RequestSessionTypeIds = [sessionTypeId],
                RequestStartDate = dayStart,
                RequestEndDate = dayEnd,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        }, false, "GetBookableItems", ct));
        return (items, truncated);
    }

    public async Task<(List<Staff> Items, bool Truncated)> GetStaffAsync(CancellationToken ct)
    {
        var (items, truncated, _) = await Paged<Staff>((offset, limit) => Call(async token =>
        {
            var r = await _client.StaffApi.GetStaff(new GetStaffOperationRequest
            { SiteId = Site, Authorization = token, RequestLimit = limit, RequestOffset = offset }, cancellationToken: ct);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        }, false, "GetStaff", ct));
        return (items, truncated);
    }

    public async Task<ClientWithSuspensionInfo?> GetClientByIdAsync(string clientId, CancellationToken ct)
    {
        var r = await Call(token => _client.ClientApi.GetClients(new GetClientsOperationRequest
        { SiteId = Site, Authorization = token, RequestClientIDs = [clientId] }, cancellationToken: ct), false, "GetClients", ct);
        return r.Clients?.FirstOrDefault(c => string.Equals(c.Id, clientId, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<List<VisitWithWaitlistInfo>> GetClientScheduleAsync(
        string clientId, DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        var (items, _, _) = await Paged<VisitWithWaitlistInfo>((offset, limit) => Call(async token =>
        {
            var r = await _client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = Site,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = start,
                RequestEndDate = end,
                RequestIncludeWaitlistEntries = true,
                RequestLimit = limit,
                RequestOffset = offset,
            }, cancellationToken: ct);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        }, false, "GetClientSchedule", ct));
        return items;
    }

    // ---------- writes (never resent by the SDK; the application settles unknown outcomes) ----------

    public async Task<Client?> AddClientAsync(AddClientRequest body, CancellationToken ct)
    {
        var r = await Call(token => _client.ClientApi.AddClient(new AddClientOperationRequest
        { SiteId = Site, Authorization = token, Body = body }, NoRetry, ct), true, "AddClient", ct);
        return r.Client;
    }

    public async Task<AddClientToClassVisit?> AddClientToClassAsync(string clientId, int classId, CancellationToken ct)
    {
        var r = await Call(token => _client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
        {
            SiteId = Site,
            Authorization = token,
            Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, BookAsDropIn = true },
        }, NoRetry, ct), true, "AddClientToClass", ct);
        return r.Visit;
    }

    public async Task RemoveClientFromClassAsync(string clientId, int classId, long visitId, CancellationToken ct)
    {
        await Call(token => _client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
        {
            SiteId = Site,
            Authorization = token,
            Body = new RemoveClientFromClassRequest { ClientId = clientId, ClassId = classId, VisitId = checked((int)visitId) },
        }, NoRetry, ct), true, "RemoveClientFromClass", ct);
    }

    public async Task<Appointment?> AddAppointmentAsync(AddAppointmentRequest body, CancellationToken ct)
    {
        var r = await Call(token => _client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
        { SiteId = Site, Authorization = token, Body = body }, NoRetry, ct), true, "AddAppointment", ct);
        return r.Appointment;
    }

    public async Task<Appointment?> CancelAppointmentAsync(long appointmentId, CancellationToken ct)
    {
        var r = await Call(token => _client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
        {
            SiteId = Site,
            Authorization = token,
            Body = new UpdateAppointmentRequest { AppointmentId = appointmentId, Execute = "cancel" },
        }, NoRetry, ct), true, "UpdateAppointment", ct);
        return r.Appointment;
    }
}
