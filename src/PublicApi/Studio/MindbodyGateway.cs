using System;
using System.Collections.Generic;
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

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A list read from Mindbody; Truncated is true when the page guard stopped the walk early.</summary>
public sealed record Listed<T>(IReadOnlyList<T> Items, bool Truncated);

/// <summary>
/// The only place that calls the Mindbody SDK. Adds the site id and the staff token to every request,
/// re-issues the staff token once when Mindbody refuses it, and turns every SDK failure into a
/// StudioException (caller-correctable -> 4xx, ours/upstream -> 5xx). Writes whose outcome is unknown
/// surface as StudioUnknownOutcomeException so the caller can reconcile.
/// </summary>
public sealed class MindbodyGateway
{
    private const int PageSize = 100;
    private const int MaxPages = 50;

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodyStaffTokenProvider _tokens;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, MindbodyStaffTokenProvider tokens,
        IOptionsMonitor<MindbodySettings> settings, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _tokens = tokens;
        _settings = settings;
        _logger = logger;
    }

    private string Site => _settings.CurrentValue.SiteId!;

    // ---------------------------------------------------------------- plumbing

    private async Task<T> CallAsync<T>(string op, bool write, Func<string, Task<T>> call, CancellationToken ct, bool needsToken = true)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = needsToken ? await _tokens.GetAsync(ct) : string.Empty;
            try
            {
                return await call(token);
            }
            catch (ApiException<RawError> ex) when (attempt == 0 && (int)ex.StatusCode is 401 or 403)
            {
                _logger.LogWarning("Mindbody {Op} refused the staff token (HTTP {Status}); re-issuing once", op, (int)ex.StatusCode);
                _tokens.Invalidate(token);
            }
            catch (ApiException<RawError> ex)
            {
                throw Translate(op, write, ex);
            }
            catch (ResponseDeserializationException ex)
            {
                var status = (int)ex.StatusCode;
                _logger.LogError(ex, "Mindbody {Op} returned an unreadable body (HTTP {Status})", op, status);
                if (write && (status is >= 200 and < 300 or >= 500))
                    throw new StudioUnknownOutcomeException("The studio's answer could not be read; the outcome is being checked.", ex);
                throw new StudioException(502, "The studio returned a response that could not be processed.", ex);
            }
            catch (SdkConnectionException ex)
            {
                _logger.LogError(ex, "Mindbody {Op} got no usable answer", op);
                if (write) throw new StudioUnknownOutcomeException("The studio did not answer in time; the outcome is being checked.", ex);
                throw new StudioException(504, "The studio did not answer in time.", ex);
            }
            catch (AuthSchemeException ex)
            {
                throw new StudioException(502, "Studio API credentials are not configured.", ex);
            }
        }
    }

    private StudioException Translate(string op, bool write, ApiException<RawError> ex)
    {
        var status = (int)ex.StatusCode;
        var (code, message) = ReadError(ex.Error);
        _logger.LogWarning("Mindbody {Op} failed: HTTP {Status} code={Code} message={Message}", op, status, code, message);
        var reason = string.IsNullOrWhiteSpace(message) ? $"HTTP {status}" : message;
        var detail = string.IsNullOrWhiteSpace(code) ? reason : $"{reason} ({code})";

        if (status is 401 or 403)
            return new StudioException(502, "The studio refused this service's access (" + op + ").", ex);
        if (status == 429)
            return new StudioException(503, "The studio is busy; try again shortly.", ex) { RetryAfterSeconds = 5 };
        if (status >= 500)
            return write
                ? new StudioUnknownOutcomeException("The studio failed while processing the request; the outcome is being checked.", ex)
                : new StudioException(502, "The studio is unavailable.", ex);
        if (status == 404) return new StudioException(404, "The studio could not find it: " + detail, ex);
        return new StudioException(422, "The studio refused the request: " + detail, ex);
    }

    private static (string? Code, string? Message) ReadError(RawError raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsString());
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("Error", out var e)
                && e.ValueKind == JsonValueKind.Object)
            {
                string? code = e.TryGetProperty("Code", out var c) ? c.ToString() : null;
                string? msg = e.TryGetProperty("Message", out var m) ? m.GetString() : null;
                return (code, msg);
            }
        }
        catch (JsonException) { }
        return (null, null);
    }

    /// <summary>Walks offset/limit pages with a hard page cap; reports truncation instead of hiding it.</summary>
    private async Task<Listed<T>> PagedAsync<T>(Func<int, Task<(IReadOnlyList<T>? Items, int? Total)>> fetch)
    {
        var all = new List<T>();
        for (var page = 0; page < MaxPages; page++)
        {
            var (items, total) = await fetch(page * PageSize);
            if (items is null || items.Count == 0) return new Listed<T>(all, false);
            all.AddRange(items);
            if (total is int t ? all.Count >= t : items.Count < PageSize) return new Listed<T>(all, false);
        }
        return new Listed<T>(all, true);
    }

    // ---------------------------------------------------------------- site

    public async Task<string> GetSiteTimeZoneAsync(CancellationToken ct)
    {
        // GetSites has no siteId header, and Mindbody refuses a staff token without one: ask without a token (the API key suffices).
        var r = await CallAsync("GetSites", false, _ => _client.SiteApi.GetSites(new GetSitesOperationRequest
        {
            RequestSiteIds = new[] { int.Parse(Site, System.Globalization.CultureInfo.InvariantCulture) },
        }, new MindbodyPublicApi.Core.RequestOptions
        {
            // A null value removes the (empty) authorization header the record would otherwise send.
            Headers = new[] { new MindbodyPublicApi.Core.Models.HeaderParam("authorization", null) },
        }, ct), ct, needsToken: false);
        var tz = r.Sites is { Count: > 0 } ? r.Sites[0].TimeZone : null;
        if (string.IsNullOrWhiteSpace(tz)) throw new StudioException(502, "The studio did not report its time zone.");
        return tz;
    }

    public Task<Listed<Location>> GetLocationsAsync(CancellationToken ct) =>
        PagedAsync<Location>(async off =>
        {
            var r = await CallAsync("GetLocations", false, t => _client.SiteApi.GetLocations(new GetLocationsOperationRequest
            { RequestLimit = PageSize, RequestOffset = off, SiteId = Site, Authorization = t }, cancellationToken: ct), ct);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        });

    public Task<Listed<SessionType>> GetSessionTypesAsync(CancellationToken ct) =>
        PagedAsync<SessionType>(async off =>
        {
            var r = await CallAsync("GetSessionTypes", false, t => _client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            { RequestLimit = PageSize, RequestOffset = off, SiteId = Site, Authorization = t }, cancellationToken: ct), ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        });

    // ---------------------------------------------------------------- classes

    public Task<Listed<Class>> GetClassesAsync(DateTimeOffset start, DateTimeOffset end, IReadOnlyList<int>? classIds,
        string? clientId, bool consumerView, CancellationToken ct) =>
        PagedAsync<Class>(async off =>
        {
            var r = await CallAsync("GetClasses", false, t => _client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                RequestStartDateTime = start,
                RequestEndDateTime = end,
                RequestClassIds = classIds,
                RequestClientId = clientId,
                RequestHideCanceledClasses = consumerView ? true : null,
                RequestSchedulingWindow = consumerView ? true : null,
                RequestLimit = PageSize,
                RequestOffset = off,
                SiteId = Site,
                Authorization = t,
            }, cancellationToken: ct), ct);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        });

    public async Task<AddClientToClassVisit?> AddClientToClassAsync(string clientId, int classId, CancellationToken ct)
    {
        var r = await CallAsync("AddClientToClass", true, t => _client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
        {
            SiteId = Site,
            Authorization = t,
            Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, SendEmail = false },
        }, cancellationToken: ct), ct);
        return r.Visit;
    }

    public Task RemoveClientFromClassAsync(string clientId, int classId, long visitId, CancellationToken ct) =>
        CallAsync("RemoveClientFromClass", true, t => _client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
        {
            SiteId = Site,
            Authorization = t,
            Body = new RemoveClientFromClassRequest
            {
                ClientId = clientId,
                ClassId = classId,
                VisitId = checked((int)visitId),
                SendEmail = false,
            },
        }, cancellationToken: ct), ct);

    public Task<Listed<VisitWithWaitlistInfo>> GetClientScheduleAsync(string clientId, DateTimeOffset start, DateTimeOffset end, CancellationToken ct) =>
        PagedAsync<VisitWithWaitlistInfo>(async off =>
        {
            var r = await CallAsync("GetClientSchedule", false, t => _client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                RequestClientId = clientId,
                RequestStartDate = start,
                RequestEndDate = end,
                RequestLimit = PageSize,
                RequestOffset = off,
                SiteId = Site,
                Authorization = t,
            }, cancellationToken: ct), ct);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        });

    // ---------------------------------------------------------------- appointments

    public async Task<IReadOnlyList<string>> GetActiveSessionTimesAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await CallAsync("GetActiveSessionTimes", false, t => _client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            RequestSessionTypeIds = new[] { sessionTypeId },
            SiteId = Site,
            Authorization = t,
        }, cancellationToken: ct), ct);
        var set = r.SessionTypeActiveSessionTimes;
        if (set is null) return Array.Empty<string>();
        foreach (var s in set)
            if (s.SessionTypeId == sessionTypeId) return s.ActiveSessionTimes ?? (IReadOnlyList<string>)Array.Empty<string>();
        return Array.Empty<string>();
    }

    public Task<Listed<Availability>> GetBookableItemsAsync(int sessionTypeId, DateTimeOffset start, DateTimeOffset end, CancellationToken ct) =>
        PagedAsync<Availability>(async off =>
        {
            var r = await CallAsync("GetBookableItems", false, t => _client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                RequestSessionTypeIds = new[] { sessionTypeId },
                RequestStartDate = start,
                RequestEndDate = end,
                RequestLimit = PageSize,
                RequestOffset = off,
                SiteId = Site,
                Authorization = t,
            }, cancellationToken: ct), ct);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        });

    public async Task<Appointment?> AddAppointmentAsync(AddAppointmentRequest body, CancellationToken ct)
    {
        var r = await CallAsync("AddAppointment", true, t => _client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
        {
            SiteId = Site,
            Authorization = t,
            Body = body,
        }, cancellationToken: ct), ct);
        return r.Appointment;
    }

    public Task UpdateAppointmentCancelAsync(long appointmentId, CancellationToken ct) =>
        CallAsync("UpdateAppointment", true, t => _client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
        {
            SiteId = Site,
            Authorization = t,
            Body = new UpdateAppointmentRequest { AppointmentId = appointmentId, Execute = "cancel", SendEmail = false },
        }, cancellationToken: ct), ct);

    public Task<Listed<Appointment>> GetStaffAppointmentsAsync(string clientId, DateTimeOffset start, DateTimeOffset end, CancellationToken ct) =>
        PagedAsync<Appointment>(async off =>
        {
            var r = await CallAsync("GetStaffAppointments", false, t => _client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                RequestClientId = clientId,
                RequestStartDate = start,
                RequestEndDate = end,
                RequestLimit = PageSize,
                RequestOffset = off,
                SiteId = Site,
                Authorization = t,
            }, cancellationToken: ct), ct);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        });

    // ---------------------------------------------------------------- clients

    public async Task<IReadOnlyList<string>> GetRequiredClientFieldsAsync(CancellationToken ct)
    {
        var r = await CallAsync("GetRequiredClientFields", false, t => _client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
        { SiteId = Site, Authorization = t }, cancellationToken: ct), ct);
        return r.RequiredClientFields ?? (IReadOnlyList<string>)Array.Empty<string>();
    }

    public async Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct)
    {
        var r = await CallAsync("GetClientReferralTypes", false, t => _client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        { SiteId = Site, Authorization = t }, cancellationToken: ct), ct);
        return r.ReferralTypes ?? (IReadOnlyList<string>)Array.Empty<string>();
    }

    public Task<Listed<ClientDuplicate>> FindDuplicatesAsync(string firstName, string lastName, string email, CancellationToken ct) =>
        PagedAsync<ClientDuplicate>(async off =>
        {
            var r = await CallAsync("GetClientDuplicates", false, t => _client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
            {
                RequestFirstName = firstName,
                RequestLastName = lastName,
                RequestEmail = email,
                RequestLimit = PageSize,
                RequestOffset = off,
                SiteId = Site,
                Authorization = t,
            }, cancellationToken: ct), ct);
            return (r.ClientDuplicates, r.PaginationResponse?.TotalResults);
        });

    public async Task<string> AddClientAsync(AddClientRequest body, CancellationToken ct)
    {
        var r = await CallAsync("AddClient", true, t => _client.ClientApi.AddClient(new AddClientOperationRequest
        {
            SiteId = Site,
            Authorization = t,
            Body = body,
        }, cancellationToken: ct), ct);
        var id = r.Client?.Id;
        if (string.IsNullOrEmpty(id)) throw new StudioUnknownOutcomeException("The studio did not return the new client.");
        return id;
    }

    public Task<Listed<ClientWithSuspensionInfo>> SearchClientsAsync(string text, CancellationToken ct) =>
        PagedAsync<ClientWithSuspensionInfo>(async off =>
        {
            var r = await CallAsync("GetClients", false, t => _client.ClientApi.GetClients(new GetClientsOperationRequest
            {
                RequestSearchText = text,
                RequestLimit = PageSize,
                RequestOffset = off,
                SiteId = Site,
                Authorization = t,
            }, cancellationToken: ct), ct);
            return (r.Clients, r.PaginationResponse?.TotalResults);
        });

    // ---------------------------------------------------------------- staff

    public Task<Listed<Staff>> GetStaffAsync(CancellationToken ct) =>
        PagedAsync<Staff>(async off =>
        {
            var r = await CallAsync("GetStaff", false, t => _client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                RequestLimit = PageSize,
                RequestOffset = off,
                SiteId = Site,
                Authorization = t,
            }, cancellationToken: ct), ct);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        });
}
