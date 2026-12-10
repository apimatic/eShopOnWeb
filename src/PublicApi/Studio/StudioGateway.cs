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
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>A list read from the studio, and whether it was cut short before the whole list was read.</summary>
public record StudioList<T>(IReadOnlyList<T> Items, bool Truncated);

/// <summary>
/// The only place that talks to Mindbody through the SDK: it supplies the site and the staff token on every
/// request, pages reads by hand, and turns every SDK failure into a <see cref="StudioException"/>.
/// </summary>
public class StudioGateway
{
    private const int PageSize = 100;
    private const int MaxPages = 20;

    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenProvider _tokens;
    private readonly string _siteId;
    private readonly ILogger<StudioGateway> _logger;

    public StudioGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens,
        IOptions<MindbodySettings> settings, ILogger<StudioGateway> logger)
    {
        _client = client;
        _tokens = tokens;
        _siteId = settings.Value.SiteId!;
        _logger = logger;
    }

    // ---------------------------------------------------------------- reads

    public async Task<Site> GetSiteAsync(CancellationToken ct)
    {
        var response = await Read("GetSites", (t, c) => _client.SiteApi.GetSites(
            new GetSitesOperationRequest { Authorization = t },
            // The request record has no SiteId member, yet the staff token is only valid for its own site.
            new RequestOptions { Headers = new[] { new HeaderParam("siteId", _siteId) } },
            cancellationToken: c), ct);
        return response.Sites?.FirstOrDefault(x => x.Id.ToString() == _siteId)
            ?? throw new StudioException(503, "The studio site is unavailable.");
    }

    public async Task<IReadOnlyList<SessionType>> GetSessionTypesAsync(CancellationToken ct)
    {
        var list = await Paged<SessionType>("GetSessionTypes", async (offset, c) =>
        {
            var r = await Read("GetSessionTypes", (t, cc) => _client.SiteApi.GetSessionTypes(
                new GetSessionTypesOperationRequest
                {
                    SiteId = _siteId, Authorization = t,
                    RequestLimit = PageSize, RequestOffset = offset,
                }, cancellationToken: cc), c);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        }, ct);
        return list.Items;
    }

    public async Task<IReadOnlyList<Location>> GetLocationsAsync(CancellationToken ct)
    {
        var r = await Read("GetLocations", (t, c) => _client.SiteApi.GetLocations(
            new GetLocationsOperationRequest { SiteId = _siteId, Authorization = t }, cancellationToken: c), ct);
        return r.Locations ?? new List<Location>();
    }

    public async Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct)
    {
        var r = await Read("GetClientReferralTypes", (t, c) => _client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = _siteId, Authorization = t }, cancellationToken: c), ct);
        return r.ReferralTypes ?? new List<string>();
    }

    public async Task<IReadOnlyList<string>> GetRequiredClientFieldsAsync(CancellationToken ct)
    {
        var r = await Read("GetRequiredClientFields", (t, c) => _client.ClientApi.GetRequiredClientFields(
            new GetRequiredClientFieldsRequest { SiteId = _siteId, Authorization = t }, cancellationToken: c), ct);
        return r.RequiredClientFields ?? new List<string>();
    }

    /// <summary>Classes whose date lies in [from, to]; the studio compares dates only.</summary>
    public Task<StudioList<Class>> GetClassesAsync(DateOnly from, DateOnly to, IReadOnlyList<int>? classIds,
        CancellationToken ct)
        => Paged<Class>("GetClasses", async (offset, c) =>
        {
            var zone = await GetZoneAsync(c);
            var r = await Read("GetClasses", (t, cc) => _client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _siteId, Authorization = t,
                RequestStartDateTime = Noon(from, zone), RequestEndDateTime = Noon(to, zone),
                RequestHideCanceledClasses = true,
                RequestClassIds = classIds,
                RequestLimit = PageSize, RequestOffset = offset,
            }, cancellationToken: cc), c);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        }, ct);

    public async Task<GetActiveSessionTimesResponse> GetActiveSessionTimesAsync(int sessionTypeId, CancellationToken ct)
        => await Read("GetActiveSessionTimes", (t, c) => _client.AppointmentApi.GetActiveSessionTimes(
            new GetActiveSessionTimesOperationRequest
            {
                SiteId = _siteId, Authorization = t,
                RequestSessionTypeIds = new[] { sessionTypeId },
                RequestLimit = PageSize,
            }, cancellationToken: c), ct);

    public Task<StudioList<Availability>> GetBookableItemsAsync(int sessionTypeId, DateOnly day, CancellationToken ct)
        => Paged<Availability>("GetBookableItems", async (offset, c) =>
        {
            var zone = await GetZoneAsync(c);
            var r = await Read("GetBookableItems", (t, cc) => _client.AppointmentApi.GetBookableItems(
                new GetBookableItemsOperationRequest
                {
                    SiteId = _siteId, Authorization = t,
                    RequestSessionTypeIds = new[] { sessionTypeId },
                    RequestStartDate = Noon(day, zone), RequestEndDate = Noon(day, zone),
                    RequestLimit = PageSize, RequestOffset = offset,
                }, cancellationToken: cc), c);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        }, ct);

    public async Task<ClientWithSuspensionInfo?> GetClientByIdAsync(string clientId, CancellationToken ct)
    {
        var r = await Read("GetClients", (t, c) => _client.ClientApi.GetClients(new GetClientsOperationRequest
        {
            SiteId = _siteId, Authorization = t, RequestClientIDs = new[] { clientId },
        }, cancellationToken: c), ct);
        return r.Clients?.FirstOrDefault(x => string.Equals(x.Id, clientId, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<ClientDuplicate?> FindDuplicateAsync(string firstName, string lastName, string email, CancellationToken ct)
    {
        var r = await Read("GetClientDuplicates", (t, c) => _client.ClientApi.GetClientDuplicates(
            new GetClientDuplicatesOperationRequest
            {
                SiteId = _siteId, Authorization = t,
                RequestFirstName = firstName, RequestLastName = lastName, RequestEmail = email,
            }, cancellationToken: c), ct);
        return r.ClientDuplicates?.FirstOrDefault();
    }

    public Task<StudioList<Visit>> GetClientVisitsAsync(string clientId, DateOnly from, DateOnly to, CancellationToken ct)
        => Paged<Visit>("GetClientVisits", async (offset, c) =>
        {
            var zone = await GetZoneAsync(c);
            var r = await Read("GetClientVisits", (t, cc) => _client.ClientApi.GetClientVisits(
                new GetClientVisitsOperationRequest
                {
                    SiteId = _siteId, Authorization = t, RequestClientId = clientId,
                    RequestStartDate = Noon(from, zone), RequestEndDate = Noon(to, zone),
                    RequestLimit = PageSize, RequestOffset = offset,
                }, cancellationToken: cc), c);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        }, ct);

    public Task<StudioList<Appointment>> GetAppointmentsAsync(string? clientId, IReadOnlyList<int>? ids,
        DateOnly from, DateOnly to, CancellationToken ct)
        => Paged<Appointment>("GetStaffAppointments", async (offset, c) =>
        {
            var zone = await GetZoneAsync(c);
            var r = await Read("GetStaffAppointments", (t, cc) => _client.AppointmentApi.GetStaffAppointments(
                new GetStaffAppointmentsOperationRequest
                {
                    SiteId = _siteId, Authorization = t, RequestClientId = clientId, RequestAppointmentIds = ids,
                    RequestStartDate = Noon(from, zone), RequestEndDate = Noon(to, zone),
                    RequestLimit = PageSize, RequestOffset = offset,
                }, cancellationToken: cc), c);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        }, ct);

    public Task<StudioList<Staff>> GetStaffAsync(CancellationToken ct)
        => Paged<Staff>("GetStaff", async (offset, c) =>
        {
            var r = await Read("GetStaff", (t, cc) => _client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _siteId, Authorization = t, RequestIncludeInactive = true,
                RequestLimit = PageSize, RequestOffset = offset,
            }, cancellationToken: cc), c);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        }, ct);

    // ---------------------------------------------------------------- writes

    public async Task<AddClientResponse> AddClientAsync(AddClientRequest body, CancellationToken ct)
        => await Write("AddClient", (t, c) => _client.ClientApi.AddClient(new AddClientOperationRequest
        {
            SiteId = _siteId, Authorization = t, Body = body,
        }, cancellationToken: c), ct);

    public async Task<AddClientToClassResponse> AddClientToClassAsync(string clientId, int classId, CancellationToken ct)
        => await Write("AddClientToClass", (t, c) => _client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
        {
            SiteId = _siteId, Authorization = t,
            Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, Waitlist = false, SendEmail = false },
        }, cancellationToken: c), ct);

    public async Task RemoveClientFromClassAsync(string clientId, int classId, long visitId, CancellationToken ct)
        => await Write("RemoveClientFromClass", (t, c) => _client.ClassApi.RemoveClientFromClass(
            new RemoveClientFromClassOperationRequest
            {
                SiteId = _siteId, Authorization = t,
                Body = new RemoveClientFromClassRequest
                {
                    ClientId = clientId, ClassId = classId, VisitId = (int)visitId, LateCancel = false, SendEmail = false,
                },
            }, cancellationToken: c), ct);

    public async Task<AddAppointmentResponse> AddAppointmentAsync(AddAppointmentRequest body, CancellationToken ct)
        => await Write("AddAppointment", (t, c) => _client.AppointmentApi.AddAppointment(
            new AddAppointmentOperationRequest { SiteId = _siteId, Authorization = t, Body = body }, cancellationToken: c), ct);

    public async Task CancelAppointmentAsync(long appointmentId, CancellationToken ct)
        => await Write("UpdateAppointment", (t, c) => _client.AppointmentApi.UpdateAppointment(
            new UpdateAppointmentOperationRequest
            {
                SiteId = _siteId, Authorization = t,
                Body = new UpdateAppointmentRequest { AppointmentId = appointmentId, Execute = "cancel", SendEmail = false },
            }, cancellationToken: c), ct);

    // ---------------------------------------------------------------- plumbing

    /// <summary>
    /// A day as the studio wants it. The SDK sends every date-time as UTC and the studio reads it as an instant in
    /// its own time zone, so midday on that day in the studio zone names the day unambiguously.
    /// </summary>
    private static DateTimeOffset Noon(DateOnly d, TimeZoneInfo zone)
    {
        var local = d.ToDateTime(new TimeOnly(12, 0));
        return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
    }

    private DateTime _zoneAt;
    private TimeZoneInfo? _zone;

    /// <summary>The studio time zone, read from its site and kept for a few minutes.</summary>
    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        if (_zone is { } known && DateTime.UtcNow - _zoneAt < TimeSpan.FromMinutes(10))
            return known;

        var site = await GetSiteAsync(ct);
        try
        {
            var zone = TimeZoneInfo.FindSystemTimeZoneById(site.TimeZone ?? string.Empty);
            _zone = zone;
            _zoneAt = DateTime.UtcNow;
            return zone;
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            _logger.LogError("The studio time zone is not known to this host");
            throw new StudioException(503, "The studio time zone could not be resolved.", ex);
        }
    }

    private Task<T> Read<T>(string op, Func<string, CancellationToken, Task<T>> call, CancellationToken ct)
        => Run(op, call, write: false, ct);

    private Task<T> Write<T>(string op, Func<string, CancellationToken, Task<T>> call, CancellationToken ct)
        => Run(op, call, write: true, ct);

    private async Task<T> Run<T>(string op, Func<string, CancellationToken, Task<T>> call, bool write, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await _tokens.GetAsync(ct);
            try
            {
                return await call(token, ct);
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                // The studio refused our token before doing anything: drop it, issue a new one, ask again once.
                _logger.LogWarning("Studio {Operation} refused the staff token; issuing a new one", op);
                _tokens.Invalidate(token);
            }
            catch (OperationCanceledException ex) when (write)
            {
                // The request budget ran out after a write was sent: the studio may have acted.
                _logger.LogError("Studio {Operation} was cut off by the request budget", op);
                throw new StudioUnknownOutcomeException(ex);
            }
            catch (ApiException<RawError> ex)
            {
                throw Refusal(op, ex);
            }
            catch (ResponseDeserializationException ex)
            {
                _logger.LogError("Studio {Operation} returned an unreadable body, HTTP {Status}", op, (int)ex.StatusCode);
                if (write && (int)ex.StatusCode is >= 200 and < 300)
                    throw new StudioUnknownOutcomeException(ex);
                throw new StudioException(503, "The studio is unavailable.", ex);
            }
            catch (SdkTimeoutException ex)
            {
                _logger.LogError("Studio {Operation} timed out", op);
                if (write) throw new StudioUnknownOutcomeException(ex);
                throw new StudioException(504, "The studio did not answer in time.", ex);
            }
            catch (SdkConnectionException ex)
            {
                _logger.LogError("Studio {Operation} could not reach the studio", op);
                if (write) throw new StudioUnknownOutcomeException(ex);
                throw new StudioException(503, "The studio is unavailable.", ex);
            }
            catch (ApiException ex)
            {
                _logger.LogError("Studio {Operation} failed with HTTP {Status}", op, (int)ex.StatusCode);
                throw new StudioException(503, "The studio is unavailable.", ex);
            }
            catch (AuthSchemeException ex)
            {
                _logger.LogError(ex, "Studio credentials are missing or unusable");
                throw new StudioException(503, "The studio is unavailable.", ex);
            }
        }
    }

    /// <summary>
    /// A refusal from Mindbody. What the caller can fix (400, 404, 409) is returned as a 4xx with the studio's
    /// reason; our own credentials, permissions and quota (401, 403, 429) and studio failures are not the caller's.
    /// </summary>
    private StudioException Refusal(string op, ApiException<RawError> ex)
    {
        var status = (int)ex.StatusCode;
        var (code, message) = ReadError(ex.Error);
        _logger.LogWarning("Studio {Operation} refused: HTTP {Status}, code {Code}", op, status, code);

        return status switch
        {
            400 or 422 => new StudioException(422, message ?? "The studio refused the request.", ex),
            404 => new StudioException(404, message ?? "The studio has no such record.", ex),
            409 => new StudioException(409, message ?? "The studio refused the request.", ex),
            403 when message is not null && (op == "AddClientToClass" || op == "AddAppointment")
                => new StudioException(422, message, ex),
            429 => new StudioException(503, "The studio is busy; please try again.", ex),
            _ => new StudioException(503, "The studio is unavailable.", ex),
        };
    }

    private static (string? Code, string? Message) ReadError(RawError error)
    {
        try
        {
            using var doc = JsonDocument.Parse(error.ReadAsString());
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
            {
                var code = e.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                var msg = e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                return (code, msg);
            }
        }
        catch (JsonException)
        {
        }
        return (null, null);
    }

    /// <summary>Reads pages by hand; the result says whether it was cut short at the page ceiling.</summary>
    private async Task<StudioList<T>> Paged<T>(string op,
        Func<int, CancellationToken, Task<(IReadOnlyList<T>? Items, int? Total)>> fetch, CancellationToken ct)
    {
        var all = new List<T>();
        for (var page = 0; page < MaxPages; page++)
        {
            var (items, total) = await fetch(all.Count, ct);
            if (items is null || items.Count == 0)
                return new StudioList<T>(all, false);
            all.AddRange(items);
            if (total is not null ? all.Count >= total : items.Count < PageSize)
                return new StudioList<T>(all, false);
        }
        _logger.LogWarning("Studio {Operation} read stopped at the page ceiling", op);
        return new StudioList<T>(all, true);
    }
}
