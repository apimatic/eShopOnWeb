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
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public sealed record Paged<T>(List<T> Items, bool Truncated, int? Total);

/// <summary>
/// The one place that calls the Mindbody SDK. Every call is translated to a <see cref="StudioException"/> (a definite
/// failure, with a 4xx/5xx status and a reason) or, for a write whose answer was lost, a
/// <see cref="MindbodyUnknownOutcomeException"/>. Reads that need a staff token get one from <see cref="StaffTokenProvider"/>.
/// </summary>
public class MindbodyGateway
{
    private const int PageLimit = 100;
    private const int MaxPages = 30;

    private static readonly TimeSpan WriteAttemptTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ZoneRefresh = TimeSpan.FromHours(6);

    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenProvider _tokens;
    private readonly string _siteId;
    private readonly ILogger<MindbodyGateway> _logger;

    private readonly SemaphoreSlim _zoneGate = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _zoneLoaded;

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens, MindbodySettings settings, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _tokens = tokens;
        _siteId = settings.SiteId!;
        _logger = logger;
    }

    // ---------------------------------------------------------------- site

    /// <summary>The studio's time zone. Only the zone is cached: every instant is converted with it, so DST changes are followed.</summary>
    public async Task<TimeZoneInfo> GetSiteZoneAsync(CancellationToken ct)
    {
        var zone = _zone;
        if (zone is not null && DateTimeOffset.UtcNow - _zoneLoaded < ZoneRefresh) return zone;

        await _zoneGate.WaitAsync(ct);
        try
        {
            if (_zone is not null && DateTimeOffset.UtcNow - _zoneLoaded < ZoneRefresh) return _zone;

            var siteIds = int.TryParse(_siteId, out var id) ? new[] { id } : null;
            var response = await Run("GetSites", write: false, staff: false, _ => _client.SiteApi.GetSites(
                new GetSitesOperationRequest { RequestSiteIds = siteIds }, NoUserToken, ct), ct);

            var name = response.Sites?.FirstOrDefault()?.TimeZone;
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new StudioException(503, "The studio's time zone is not available.");
            }

            try
            {
                _zone = TimeZoneInfo.FindSystemTimeZoneById(name);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                _logger.LogError(ex, "Studio time zone {Zone} is not known on this host", name);
                throw new StudioException(503, "The studio's time zone could not be resolved.", ex);
            }

            _zoneLoaded = DateTimeOffset.UtcNow;
            return _zone;
        }
        finally
        {
            _zoneGate.Release();
        }
    }

    public Task<Paged<SessionType>> GetSessionTypesAsync(bool onlineOnly, CancellationToken ct) =>
        ReadAll<SessionType>("GetSessionTypes", async (offset, limit) =>
        {
            var r = await Run("GetSessionTypes", false, false, _ => _client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _siteId, RequestOnlineOnly = onlineOnly ? true : null, RequestLimit = limit, RequestOffset = offset,
            }, NoUserToken, ct), ct);
            return (r.SessionTypes, r.PaginationResponse);
        });

    public Task<Paged<Location>> GetLocationsAsync(CancellationToken ct) =>
        ReadAll<Location>("GetLocations", async (offset, limit) =>
        {
            var r = await Run("GetLocations", false, false, _ => _client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _siteId, RequestLimit = limit, RequestOffset = offset,
            }, NoUserToken, ct), ct);
            return (r.Locations, r.PaginationResponse);
        });

    // ---------------------------------------------------------------- classes & session times

    public Task<Paged<Class>> GetClassesAsync(DateTimeOffset start, DateTimeOffset end, IReadOnlyList<int>? classIds, bool schedulingWindow, CancellationToken ct) =>
        ReadAll<Class>("GetClasses", async (offset, limit) =>
        {
            var r = await Run("GetClasses", false, false, _ => _client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _siteId,
                RequestStartDateTime = start,
                RequestEndDateTime = end,
                RequestClassIds = classIds,
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = schedulingWindow ? true : null,
                RequestLimit = limit,
                RequestOffset = offset,
            }, NoUserToken, ct), ct);
            return (r.Classes, r.PaginationResponse);
        });

    /// <summary>The start times (time of day, "HH:mm:ss") a session type is offered at. They are increments, not availability.</summary>
    public async Task<List<string>> GetSessionTimesAsync(int sessionTypeId, CancellationToken ct)
    {
        var r = await Run("GetActiveSessionTimes", false, false, _ => _client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = _siteId, RequestSessionTypeIds = new[] { sessionTypeId },
            }, NoUserToken, ct), ct);

        // SessionTypeActiveSessionTimes is the full, unpaged set (ActiveSessionTimes is the paged one).
        return r.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes?.ToList()
               ?? new List<string>();
    }

    public Task<Paged<Availability>> GetBookableItemsAsync(int sessionTypeId, int locationId, DateTimeOffset start, DateTimeOffset end, CancellationToken ct) =>
        ReadAll<Availability>("GetBookableItems", async (offset, limit) =>
        {
            var r = await Run("GetBookableItems", false, false, _ => _client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _siteId,
                RequestSessionTypeIds = new[] { sessionTypeId },
                RequestLocationIds = new[] { locationId },
                RequestStartDate = start,
                RequestEndDate = end,
                RequestLimit = limit,
                RequestOffset = offset,
            }, NoUserToken, ct), ct);
            return (r.Availabilities, r.PaginationResponse);
        });

    // ---------------------------------------------------------------- clients

    public async Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct)
    {
        var r = await Run("GetClientReferralTypes", false, false, _ => _client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = _siteId }, NoUserToken, ct), ct);
        return r.ReferralTypes ?? new List<string>();
    }

    public async Task<IReadOnlyList<string>> GetRequiredClientFieldsAsync(CancellationToken ct)
    {
        var r = await Run("GetRequiredClientFields", false, false, _ => _client.ClientApi.GetRequiredClientFields(
            new GetRequiredClientFieldsRequest { SiteId = _siteId }, NoUserToken, ct), ct);
        return r.RequiredClientFields ?? new List<string>();
    }

    public Task<Paged<ClientDuplicate>> FindClientAsync(string firstName, string lastName, string email, CancellationToken ct) =>
        ReadAll<ClientDuplicate>("GetClientDuplicates", async (offset, limit) =>
        {
            var r = await Run("GetClientDuplicates", false, true, token => _client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
            {
                SiteId = _siteId, Authorization = token,
                RequestFirstName = firstName, RequestLastName = lastName, RequestEmail = email,
                RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.ClientDuplicates, r.PaginationResponse);
        });

    public async Task<Client> AddClientAsync(AddClientRequest body, CancellationToken ct)
    {
        var r = await Run("AddClient", write: true, staff: true, token => _client.ClientApi.AddClient(
            new AddClientOperationRequest { SiteId = _siteId, Authorization = token, Body = body },
            WriteOptions, ct), ct);
        return r.Client ?? throw new MindbodyUnknownOutcomeException("AddClient answered without a client.");
    }

    // ---------------------------------------------------------------- bookings

    public async Task<AddClientToClassVisit?> AddClientToClassAsync(string clientId, int classId, CancellationToken ct)
    {
        var r = await Run("AddClientToClass", write: true, staff: true, token => _client.ClassApi.AddClientToClass(
            new AddClientToClassOperationRequest
            {
                SiteId = _siteId, Authorization = token,
                Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId },
            }, WriteOptions, ct), ct);
        return r.Visit;
    }

    public async Task RemoveClientFromClassAsync(string clientId, int classId, long? visitId, CancellationToken ct)
    {
        await Run("RemoveClientFromClass", write: true, staff: true, token => _client.ClassApi.RemoveClientFromClass(
            new RemoveClientFromClassOperationRequest
            {
                SiteId = _siteId, Authorization = token,
                Body = new RemoveClientFromClassRequest
                {
                    ClientId = clientId, ClassId = classId,
                    VisitId = visitId is > 0 and <= int.MaxValue ? (int)visitId.Value : null,
                },
            }, WriteOptions, ct), ct);
    }

    public async Task<Appointment> AddAppointmentAsync(AddAppointmentRequest body, CancellationToken ct)
    {
        var r = await Run("AddAppointment", write: true, staff: true, token => _client.AppointmentApi.AddAppointment(
            new AddAppointmentOperationRequest { SiteId = _siteId, Authorization = token, Body = body },
            WriteOptions, ct), ct);
        return r.Appointment ?? throw new MindbodyUnknownOutcomeException("AddAppointment answered without an appointment.");
    }

    public async Task CancelAppointmentAsync(long appointmentId, CancellationToken ct)
    {
        await Run("UpdateAppointment", write: true, staff: true, token => _client.AppointmentApi.UpdateAppointment(
            new UpdateAppointmentOperationRequest
            {
                SiteId = _siteId, Authorization = token,
                Body = new UpdateAppointmentRequest { AppointmentId = appointmentId, Execute = "cancel" },
            }, WriteOptions, ct), ct);
    }

    // ---------------------------------------------------------------- reconcile reads

    public Task<Paged<VisitWithWaitlistInfo>> GetClientScheduleAsync(string clientId, DateTimeOffset start, DateTimeOffset end, CancellationToken ct) =>
        ReadAll<VisitWithWaitlistInfo>("GetClientSchedule", async (offset, limit) =>
        {
            var r = await Run("GetClientSchedule", false, true, token => _client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = _siteId, Authorization = token, RequestClientId = clientId,
                RequestStartDate = start, RequestEndDate = end, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Visits, r.PaginationResponse);
        });

    public Task<Paged<Appointment>> GetAppointmentsAsync(string clientId, IReadOnlyList<int>? appointmentIds, DateTimeOffset start, DateTimeOffset end, CancellationToken ct) =>
        ReadAll<Appointment>("GetStaffAppointments", async (offset, limit) =>
        {
            var r = await Run("GetStaffAppointments", false, true, token => _client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _siteId, Authorization = token, RequestClientId = clientId, RequestAppointmentIds = appointmentIds,
                RequestStartDate = start, RequestEndDate = end, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Appointments, r.PaginationResponse);
        });

    // ---------------------------------------------------------------- staff

    public Task<Paged<Staff>> GetStaffAsync(CancellationToken ct) =>
        ReadAll<Staff>("GetStaff", async (offset, limit) =>
        {
            // Needs the staff token: without it the API silently masks every contact field.
            var r = await Run("GetStaff", false, true, token => _client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _siteId, Authorization = token, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.StaffMembers, r.PaginationResponse);
        });

    // ---------------------------------------------------------------- plumbing

    // A write is sent once by the SDK (no resend of a possibly-processed POST); the app owns reconciliation.
    // The API-key-only calls must not carry the (empty by default) staff 'authorization' header.
    private static RequestOptions NoUserToken { get; } = new() { Headers = new[] { new MindbodyPublicApi.Core.Models.HeaderParam("authorization", null) } };

    private static RequestOptions WriteOptions { get; } = new() { MaxRetries = 0, Timeout = WriteAttemptTimeout };

    private static async Task<Paged<T>> ReadAll<T>(string op, Func<int, int, Task<(IReadOnlyList<T>? Items, PaginationResponse? Page)>> fetch)
    {
        _ = op;
        var all = new List<T>();
        int? total = null;
        var offset = 0;
        for (var pages = 1; ; pages++)
        {
            var (items, page) = await fetch(offset, PageLimit);
            var n = items?.Count ?? 0;
            if (items is not null) all.AddRange(items);
            total = page?.TotalResults ?? total;
            if (n == 0) break;
            offset += n; // advance by what came back, not by the limit asked for
            if (total.HasValue ? offset >= total.Value : n < PageLimit) break;
            if (pages >= MaxPages) return new Paged<T>(all, true, total);
        }

        return new Paged<T>(all, false, total);
    }

    private async Task<T> Run<T>(string op, bool write, bool staff, Func<string, Task<T>> call, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = staff ? await _tokens.GetAsync(ct) : string.Empty;
            try
            {
                return await call(token);
            }
            catch (ApiException ex) when (staff && attempt == 0 && ex is not ResponseDeserializationException
                                          && ex.StatusCode == HttpStatusCode.Unauthorized)
            {
                // The token was refused (expired or revoked early): get a new one and send the call again once.
                _logger.LogWarning("{Operation}: staff token refused, re-issuing", op);
                await _tokens.InvalidateAsync(token, ct);
            }
            catch (ResponseDeserializationException ex)
            {
                _logger.LogError(ex, "{Operation}: unreadable answer (HTTP {Status})", op, (int)ex.StatusCode);
                if ((int)ex.StatusCode is >= 200 and < 300 && write)
                {
                    throw new MindbodyUnknownOutcomeException($"{op}: the studio's answer could not be read.", ex);
                }

                throw Refusal(op, ex.StatusCode, null, ex);
            }
            catch (ApiException<RawError> ex)
            {
                if (write && (int)ex.StatusCode >= 500 && ex.StatusCode != HttpStatusCode.ServiceUnavailable)
                {
                    // A 5xx on a write does not say whether it was applied.
                    _logger.LogWarning("{Operation}: HTTP {Status} on a write, outcome unknown", op, (int)ex.StatusCode);
                    throw new MindbodyUnknownOutcomeException($"{op}: the studio failed after receiving the request.", ex);
                }

                throw Refusal(op, ex.StatusCode, ex.Error.ReadAsString(), ex);
            }
            catch (SdkTimeoutException ex)
            {
                _logger.LogWarning("{Operation}: no answer within {Timeout}", op, ex.Timeout);
                if (write) throw new MindbodyUnknownOutcomeException($"{op}: the studio did not answer in time.", ex);
                throw new StudioException(504, "The studio service did not answer in time.", ex);
            }
            catch (SdkConnectionException ex)
            {
                _logger.LogWarning(ex, "{Operation}: connection failure", op);
                if (write) throw new MindbodyUnknownOutcomeException($"{op}: the connection to the studio failed.", ex);
                throw new StudioException(502, "The studio service is unreachable.", ex);
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError(ex, "{Operation}: the studio API key is not usable", op);
                throw new StudioException(502, "The studio service rejected the app's credentials.", ex);
            }
        }
    }

    /// <summary>Maps a provider refusal to what the caller can act on. Our credentials and quota are not the caller's fault.</summary>
    private StudioException Refusal(string op, HttpStatusCode status, string? body, Exception inner)
    {
        string? code = null, message = null;
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("Error", out var error) && error.ValueKind == JsonValueKind.Object)
                {
                    code = error.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                    message = error.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                }
            }
            catch (JsonException)
            {
                // not JSON (a gateway answer): only the status is known
            }
        }

        var number = (int)status;
        _logger.LogWarning("{Operation}: studio refused with HTTP {Status}, code {Code}", op, number, code);

        var reason = string.IsNullOrWhiteSpace(message) ? $"The studio refused the request ({op})." : message!;
        if (!string.IsNullOrWhiteSpace(code)) reason = $"{reason} [{code}]";

        return number switch
        {
            401 or 403 => new StudioException(502, "The studio service is unavailable.", inner),
            429 => new StudioException(503, "The studio service is busy, try again shortly.", inner),
            404 => new StudioException(404, reason, inner),
            >= 400 and < 500 => new StudioException(422, reason, inner),
            _ => new StudioException(502, "The studio service failed to process the request.", inner),
        };
    }
}
