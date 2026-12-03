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

/// <summary>
/// Every Mindbody call goes through here: it adds the site id and the staff token, re-issues the token
/// once when Mindbody refuses it, and turns every SDK failure into a <see cref="StudioException"/>.
/// </summary>
public sealed class MindbodyGateway
{
    private const int PAGE_SIZE = 100;
    private const int MAX_PAGES = 50;

    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenProvider _tokens;
    private readonly string _siteId;
    private readonly ILogger<MindbodyGateway> _logger;

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens, IOptions<MindbodyOptions> options, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _tokens = tokens;
        _siteId = options.Value.SiteId!;
        _logger = logger;
    }

    // ---- plumbing -------------------------------------------------------------------------

    private async Task<T> CallAsync<T>(Func<string, Task<T>> call, CancellationToken ct, bool write = false)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await _tokens.GetAsync(ct);
            try
            {
                return await call(token);
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                // Mindbody refused the token, so nothing was processed: issue a new one and send the call again.
                _tokens.Invalidate(token);
            }
            catch (ResponseDeserializationException ex) when (write && (int)ex.StatusCode is >= 200 and < 300)
            {
                // Mindbody accepted the write but its answer could not be read: the outcome is known only by looking.
                _logger.LogWarning("A studio write was accepted but its answer could not be read");
                throw new StudioConnectionException("The studio system's answer could not be read.", ex);
            }
            catch (SdkConnectionException ex) when (write)
            {
                _logger.LogWarning("A studio write got no usable answer: {Message}", ex.Message);
                throw new StudioConnectionException("The studio system did not answer in time.", ex);
            }
            catch (Exception ex) when (ex is ApiException or SdkException)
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
                {
                    var status = (int)api.StatusCode;
                    var (code, message) = ReadError(api.Error);
                    _logger.LogWarning("Studio system answered HTTP {Status} {Code}", status, code);
                    var reason = string.IsNullOrWhiteSpace(message) ? $"The studio system refused the request (HTTP {status})." : message;
                    if (status == 404) return new StudioException(404, reason, ex);
                    if (status is 401 or 403 or 429) return new StudioException(503, "The studio system is not available right now.", ex);
                    if (status is >= 400 and < 500) return new StudioException(422, reason, ex);
                    return new StudioException(502, "The studio system failed to process the request.", ex);
                }
            case ResponseDeserializationException rde:
                _logger.LogError("Studio system answer could not be read (HTTP {Status})", (int)rde.StatusCode);
                return rde.StatusCode >= HttpStatusCode.BadRequest && rde.StatusCode < HttpStatusCode.InternalServerError
                    ? new StudioException(422, $"The studio system refused the request (HTTP {(int)rde.StatusCode}).", ex)
                    : new StudioException(502, "The studio system answered with something unreadable.", ex);
            case ApiException api:
                return new StudioException(502, "The studio system failed to process the request.", api);
            case SdkTimeoutException:
                return new StudioException(503, "The studio system did not answer in time.", ex);
            case AuthSchemeException:
                _logger.LogError("The studio system credentials are not usable");
                return new StudioException(503, "The studio system is not available right now.", ex);
            default:
                return new StudioException(503, "The studio system is not reachable right now.", ex);
        }
    }

    private static (string? Code, string? Message) ReadError(RawError raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw.ReadAsString());
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("Error", out var e) && e.ValueKind == JsonValueKind.Object)
            {
                var code = e.TryGetProperty("Code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                var msg = e.TryGetProperty("Message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                return (code, msg);
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // not JSON: no detail to give
        }
        return (null, null);
    }

    private async Task<(List<T> Items, bool Truncated)> WalkAsync<T, TResponse>(
        Func<int, string, Task<TResponse>> fetch,
        Func<TResponse, IReadOnlyList<T>?> items,
        Func<TResponse, PaginationResponse?> page,
        CancellationToken ct)
    {
        var all = new List<T>();
        for (var pageNo = 0; pageNo < MAX_PAGES; pageNo++)
        {
            var offset = pageNo * PAGE_SIZE;
            var response = await CallAsync(token => fetch(offset, token), ct);
            var batch = items(response) ?? Array.Empty<T>();
            all.AddRange(batch);
            var total = page(response)?.TotalResults;
            if (batch.Count == 0 || batch.Count < PAGE_SIZE || (total is not null && all.Count >= total))
                return (all, false);
        }
        return (all, true);
    }

    // ---- reads ----------------------------------------------------------------------------

    public async Task<string?> GetSiteTimeZoneNameAsync(CancellationToken ct)
    {
        int.TryParse(_siteId, out var id);
        var response = await CallAsync(token => _client.SiteApi.GetSites(new GetSitesOperationRequest
        {
            Authorization = token,
            RequestSiteIds = new[] { id },
        }, new RequestOptions { Headers = new[] { new HeaderParam("siteId", _siteId) } }, ct), ct); // GetSites sends no site header of its own, and a token belongs to one site
        var site = response.Sites?.FirstOrDefault(s => s.Id == id) ?? response.Sites?.FirstOrDefault();
        return site?.TimeZone;
    }

    public async Task<(List<Class> Classes, bool Truncated)> GetClassesAsync(DateTimeOffset start, DateTimeOffset end, bool shopperView, IReadOnlyList<int>? classIds, CancellationToken ct)
    {
        return await WalkAsync(
            (offset, token) => _client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = _siteId,
                Authorization = token,
                RequestStartDateTime = start.ToUniversalTime(),
                RequestEndDateTime = end.ToUniversalTime(),
                RequestHideCanceledClasses = shopperView ? true : null,
                RequestSchedulingWindow = shopperView ? true : null,
                RequestClassIds = classIds,
                RequestLimit = PAGE_SIZE,
                RequestOffset = offset,
            }, cancellationToken: ct),
            r => r.Classes,
            r => r.PaginationResponse,
            ct);
    }

    public async Task<List<Location>> GetLocationsAsync(CancellationToken ct)
    {
        var (items, _) = await WalkAsync(
            (offset, token) => _client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = _siteId,
                Authorization = token,
                RequestLimit = PAGE_SIZE,
                RequestOffset = offset,
            }, cancellationToken: ct),
            r => r.Locations,
            r => r.PaginationResponse,
            ct);
        return items;
    }

    public async Task<List<SessionType>> GetSessionTypesAsync(CancellationToken ct)
    {
        var (items, _) = await WalkAsync(
            (offset, token) => _client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = _siteId,
                Authorization = token,
                RequestLimit = PAGE_SIZE,
                RequestOffset = offset,
            }, cancellationToken: ct),
            r => r.SessionTypes,
            r => r.PaginationResponse,
            ct);
        return items;
    }

    public async Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct)
    {
        var response = await CallAsync(token => _client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest
        {
            SiteId = _siteId,
            Authorization = token,
        }, cancellationToken: ct), ct);
        return response.ReferralTypes ?? Array.Empty<string>();
    }

    public async Task<IReadOnlyList<string>> GetRequiredClientFieldsAsync(CancellationToken ct)
    {
        var response = await CallAsync(token => _client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest
        {
            SiteId = _siteId,
            Authorization = token,
        }, cancellationToken: ct), ct);
        return response.RequiredClientFields ?? Array.Empty<string>();
    }

    /// <summary>The time-of-day strings a session type can start at (not availability).</summary>
    public async Task<IReadOnlyList<string>> GetActiveSessionTimesAsync(int sessionTypeId, CancellationToken ct)
    {
        var response = await CallAsync(token => _client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = _siteId,
            Authorization = token,
            RequestSessionTypeIds = new[] { sessionTypeId },
            RequestLimit = PAGE_SIZE,
        }, cancellationToken: ct), ct);

        var perType = response.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId);
        return perType?.ActiveSessionTimes ?? response.ActiveSessionTimes ?? Array.Empty<string>();
    }

    public async Task<List<Availability>> GetBookableItemsAsync(int sessionTypeId, DateTimeOffset day, long? staffId, int? locationId, CancellationToken ct)
    {
        var (items, _) = await WalkAsync(
            (offset, token) => _client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = _siteId,
                Authorization = token,
                RequestSessionTypeIds = new[] { sessionTypeId },
                RequestStartDate = day.ToUniversalTime(),
                RequestEndDate = day.ToUniversalTime(),
                RequestStaffIds = staffId is null ? null : new[] { staffId.Value },
                RequestLocationIds = locationId is null ? null : new[] { locationId.Value },
                RequestLimit = PAGE_SIZE,
                RequestOffset = offset,
            }, cancellationToken: ct),
            r => r.Availabilities,
            r => r.PaginationResponse,
            ct);
        return items;
    }

    public async Task<(List<Staff> Staff, bool Truncated)> GetStaffAsync(CancellationToken ct)
    {
        return await WalkAsync(
            (offset, token) => _client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = _siteId,
                Authorization = token,
                RequestLimit = PAGE_SIZE,
                RequestOffset = offset,
            }, cancellationToken: ct),
            r => r.StaffMembers,
            r => r.PaginationResponse,
            ct);
    }

    public async Task<string?> FindClientIdAsync(string firstName, string lastName, string email, CancellationToken ct)
    {
        var response = await CallAsync(token => _client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
        {
            SiteId = _siteId,
            Authorization = token,
            RequestFirstName = firstName,
            RequestLastName = lastName,
            RequestEmail = email,
        }, cancellationToken: ct), ct);
        return response.ClientDuplicates?.FirstOrDefault(c => !string.IsNullOrEmpty(c.Id))?.Id;
    }

    public async Task<List<Visit>> GetClientVisitsAsync(string clientId, DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        var (items, _) = await WalkAsync(
            (offset, token) => _client.ClientApi.GetClientVisits(new GetClientVisitsOperationRequest
            {
                SiteId = _siteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = start.ToUniversalTime(),
                RequestEndDate = end.ToUniversalTime(),
                RequestLimit = PAGE_SIZE,
                RequestOffset = offset,
            }, cancellationToken: ct),
            r => r.Visits,
            r => r.PaginationResponse,
            ct);
        return items;
    }

    public async Task<List<Appointment>> GetClientAppointmentsAsync(string clientId, DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
    {
        var (items, _) = await WalkAsync(
            (offset, token) => _client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = _siteId,
                Authorization = token,
                RequestClientId = clientId,
                RequestStartDate = start.ToUniversalTime(),
                RequestEndDate = end.ToUniversalTime(),
                RequestLimit = PAGE_SIZE,
                RequestOffset = offset,
            }, cancellationToken: ct),
            r => r.Appointments,
            r => r.PaginationResponse,
            ct);
        return items;
    }

    // ---- writes ---------------------------------------------------------------------------

    public async Task<Client> AddClientAsync(AddClientRequest body, CancellationToken ct)
    {
        var response = await CallAsync(token => _client.ClientApi.AddClient(new AddClientOperationRequest
        {
            SiteId = _siteId,
            Authorization = token,
            Body = body,
        }, cancellationToken: ct), ct, write: true);
        return response.Client ?? throw new StudioException(502, "The studio system did not return the new client.");
    }

    public async Task<AddClientToClassVisit> AddClientToClassAsync(string clientId, int classId, CancellationToken ct)
    {
        var response = await CallAsync(token => _client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
        {
            SiteId = _siteId,
            Authorization = token,
            Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId },
        }, cancellationToken: ct), ct, write: true);
        return response.Visit ?? throw new StudioException(502, "The studio system did not confirm the booking.");
    }

    public async Task RemoveClientFromClassAsync(string clientId, int classId, long? visitId, CancellationToken ct)
    {
        await CallAsync(token => _client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
        {
            SiteId = _siteId,
            Authorization = token,
            Body = new RemoveClientFromClassRequest
            {
                ClientId = clientId,
                ClassId = classId,
                VisitId = visitId is null ? null : (int)visitId.Value,
            },
        }, cancellationToken: ct), ct, write: true);
    }

    public async Task<Appointment> AddAppointmentAsync(AddAppointmentRequest body, CancellationToken ct)
    {
        var response = await CallAsync(token => _client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest
        {
            SiteId = _siteId,
            Authorization = token,
            // Sent as a UTC instant ("...Z"): the studio system reads that correctly; an explicit offset it does not.
            Body = body with { StartDateTime = body.StartDateTime?.ToUniversalTime() },
        }, cancellationToken: ct), ct, write: true);
        return response.Appointment ?? throw new StudioException(502, "The studio system did not confirm the booking.");
    }

    public async Task CancelAppointmentAsync(long appointmentId, CancellationToken ct)
    {
        await CallAsync(token => _client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
        {
            SiteId = _siteId,
            Authorization = token,
            Body = new UpdateAppointmentRequest { AppointmentId = appointmentId, Execute = "cancel" },
        }, cancellationToken: ct), ct, write: true);
    }
}
