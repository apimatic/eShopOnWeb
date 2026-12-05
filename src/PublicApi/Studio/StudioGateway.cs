using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Errors;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public sealed record Paged<T>(IReadOnlyList<T> Items, int Total, bool Truncated);

/// <summary>
/// The one place that calls the Mindbody SDK. Fills the site id on every request, chooses between API-key-only and
/// staff-token calls, pages list reads and turns every SDK failure into a <see cref="StudioException"/>.
/// </summary>
public class StudioGateway
{
    public const int PageSize = 100;
    public const int DefaultMaxPages = 50;

    // Operations that need no staff token must not send the (empty, invalid) authorization header the request records default to.
    private static readonly RequestOptions NoAuth = new() { Headers = [new HeaderParam("authorization", null)] };

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly IServiceProvider _services;
    private readonly ILogger<StudioGateway> _logger;
    private StaffTokenProvider? _tokens;

    public StudioGateway(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings, IServiceProvider services, ILogger<StudioGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _services = services;
        _logger = logger;
    }

    private StaffTokenProvider Tokens => _tokens ??= _services.GetRequiredService<StaffTokenProvider>();
    private string Site => _settings.SiteId!;

    // ---------------------------------------------------------------- plumbing

    private sealed class AuthRejectedException : StudioException
    {
        public AuthRejectedException(string reason) : base((HttpStatusCode)424, reason) { }
    }

    private async Task<T> Key<T>(Func<RequestOptions, Task<T>> call) => await Translate(() => call(NoAuth));

    private async Task<T> Staff<T>(Func<string, Task<T>> call, CancellationToken ct)
    {
        var auth = await Tokens.GetAsync(ct);
        try
        {
            return await Translate(() => call(auth));
        }
        catch (AuthRejectedException)
        {
            // The token may have been revoked or expired early: issue a new one and retry once (the write was refused, not applied).
            Tokens.Invalidate(auth);
            auth = await Tokens.GetAsync(ct);
            return await Translate(() => call(auth));
        }
    }

    private async Task<T> Translate<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException<RawError> ex)
        {
            throw MapRefusal(ex.StatusCode, ex.Error, ex);
        }
        catch (ApiException<IssueTokenError> ex)
        {
            var message = ex.Error.TryGetApiErrorResponseModel(out var model) ? model.Error?.Message : null;
            _logger.LogWarning("Mindbody token request refused: HTTP {Status} {Message}", (int)ex.StatusCode, message);
            throw new StudioException(HttpStatusCode.BadGateway, "The studio refused the staff login.", inner: ex);
        }
        catch (ResponseDeserializationException ex)
        {
            var ok = (int)ex.StatusCode is >= 200 and < 300;
            _logger.LogWarning(ex, "Mindbody answered HTTP {Status} with a body that could not be read", (int)ex.StatusCode);
            throw new StudioException(HttpStatusCode.BadGateway,
                ok ? "The studio answered in a way that could not be read; the outcome is unknown." : "The studio refused the request.",
                outcomeUnknown: ok, inner: ex);
        }
        catch (SdkConnectionException ex)
        {
            // SdkTimeoutException is a leaf of SdkConnectionException: nothing usable answered, a write may still have landed.
            _logger.LogWarning(ex, "Mindbody did not answer");
            throw new StudioException(HttpStatusCode.ServiceUnavailable, "The studio did not answer in time.", outcomeUnknown: true, inner: ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Mindbody credentials are missing or could not be applied");
            throw new StudioException(HttpStatusCode.InternalServerError, "The studio integration is not configured.", inner: ex);
        }
    }

    private StudioException MapRefusal(HttpStatusCode status, RawError raw, ApiException ex)
    {
        string? code = null, message = null;
        try
        {
            var model = raw.ReadAsJson<ApiErrorResponseModel>();
            code = model?.Error?.Code;
            message = model?.Error?.Message;
        }
        catch (Exception) { /* not the documented error shape */ }

        _logger.LogWarning("Mindbody refused {Method} {Path}: HTTP {Status} code={Code}", ex.Method, ex.RequestUri?.AbsolutePath, (int)status, code);
        var reason = string.IsNullOrWhiteSpace(message) ? $"The studio refused the request (HTTP {(int)status})." : message!.Trim();
        var n = (int)status;
        if (n is 401 or 403) return new AuthRejectedException("The studio refused the staff credentials or permission: " + reason);
        if (n == 429 || n >= 500) return new StudioException(n >= 500 ? HttpStatusCode.BadGateway : HttpStatusCode.ServiceUnavailable, "The studio is temporarily unavailable.");
        if (n == 404) return StudioException.NotFound(reason);

        var lower = reason.ToLowerInvariant();
        if (lower.Contains("payment") || lower.Contains("pricing option") || lower.Contains("paid") || lower.Contains("pay for"))
            return new StudioException((HttpStatusCode)402, reason);
        if (new[] { "full", "already", "double", "conflict", "exist", "duplicate", "no longer", "overlap", "not available", "unavailable" }.Any(lower.Contains))
            return StudioException.Conflict(reason);
        return StudioException.BadRequest(reason);
    }

    private static async Task<Paged<T>> PageAsync<T>(int maxPages, Func<int, int, Task<(IReadOnlyList<T>? Items, int? Total)>> fetch)
    {
        var all = new List<T>();
        var total = 0;
        for (var page = 0; page < maxPages; page++)
        {
            var (items, reportedTotal) = await fetch(PageSize, all.Count);
            var count = items?.Count ?? 0;
            if (items is not null) all.AddRange(items);
            total = Math.Max(reportedTotal ?? 0, all.Count);
            if (count == 0 || all.Count >= total) return new Paged<T>(all, total, false);
        }
        return new Paged<T>(all, total, all.Count < total);
    }

    // ---------------------------------------------------------------- staff login, site

    internal async Task<(string Authorization, DateTimeOffset Expires)> IssueStaffTokenAsync(CancellationToken ct)
    {
        var response = await Translate(() => _client.UserToken.IssueToken(new IssueTokenRequest
        {
            SiteId = Site,
            Body = new IssueRequest { Username = _settings.Username, Password = _settings.Password },
        }, cancellationToken: ct));
        if (string.IsNullOrWhiteSpace(response.AccessToken))
            throw new StudioException(HttpStatusCode.BadGateway, "The studio did not issue a staff token.");
        var scheme = string.IsNullOrWhiteSpace(response.TokenType) ? "Bearer" : response.TokenType;
        return ($"{scheme} {response.AccessToken}", response.Expires ?? DateTimeOffset.UtcNow.AddMinutes(30));
    }

    internal async Task<string> GetSiteTimeZoneIdAsync(CancellationToken ct)
    {
        var response = await Key(o => _client.SiteApi.GetSites(new GetSitesOperationRequest
        {
            RequestSiteIds = [int.Parse(Site)],
        }, o, ct));
        var zone = response.Sites?.FirstOrDefault(s => s.Id == int.Parse(Site))?.TimeZone;
        if (string.IsNullOrWhiteSpace(zone)) throw new StudioException(HttpStatusCode.ServiceUnavailable, "The studio time zone is not available.");
        return zone;
    }

    // ---------------------------------------------------------------- catalog reads (API key only)

    public Task<Paged<MindbodyPublicApi.Models.Location>> LocationsAsync(CancellationToken ct) =>
        PageAsync<MindbodyPublicApi.Models.Location>(DefaultMaxPages, async (limit, offset) =>
        {
            var r = await Key(o => _client.SiteApi.GetLocations(new GetLocationsOperationRequest { SiteId = Site, RequestLimit = limit, RequestOffset = offset }, o, ct));
            return (r.Locations, r.PaginationResponse?.TotalResults);
        });

    public Task<Paged<SessionType>> SessionTypesAsync(bool onlineOnly, CancellationToken ct) =>
        PageAsync<SessionType>(DefaultMaxPages, async (limit, offset) =>
        {
            var r = await Key(o => _client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = Site, RequestOnlineOnly = onlineOnly, RequestLimit = limit, RequestOffset = offset,
            }, o, ct));
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        });

    public async Task<IReadOnlyList<string>> ReferralTypesAsync(CancellationToken ct)
    {
        var r = await Key(o => _client.ClientApi.GetClientReferralTypes(new GetClientReferralTypesOperationRequest { SiteId = Site }, o, ct));
        return r.ReferralTypes ?? [];
    }

    public async Task<IReadOnlyList<string>> RequiredClientFieldsAsync(CancellationToken ct)
    {
        var r = await Key(o => _client.ClientApi.GetRequiredClientFields(new GetRequiredClientFieldsRequest { SiteId = Site }, o, ct));
        return r.RequiredClientFields ?? [];
    }

    /// <summary>Start times (time of day, studio local) a session type can start at; not trainer availability.</summary>
    public async Task<IReadOnlyList<string>> ActiveSessionTimesAsync(int sessionTypeId, CancellationToken ct)
    {
        // The per-type list is complete on every page; only the merged list is paged.
        var r = await Key(o => _client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = Site, RequestSessionTypeIds = [sessionTypeId], RequestLimit = PageSize, RequestOffset = 0,
        }, o, ct));
        var perType = r.SessionTypeActiveSessionTimes?.FirstOrDefault(t => t.SessionTypeId == sessionTypeId)?.ActiveSessionTimes;
        if (perType is not null) return perType;
        var all = new List<string>();
        var total = r.PaginationResponse?.TotalResults ?? 0;
        all.AddRange(r.ActiveSessionTimes ?? []);
        while (all.Count < total)
        {
            var offset = all.Count;
            var next = await Key(o => _client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
            {
                SiteId = Site, RequestSessionTypeIds = [sessionTypeId], RequestLimit = PageSize, RequestOffset = offset,
            }, o, ct));
            if (next.ActiveSessionTimes is not { Count: > 0 } more) break;
            all.AddRange(more);
        }
        return all;
    }

    public Task<Paged<Availability>> BookableItemsAsync(int sessionTypeId, DateTimeOffset start, DateTimeOffset end, CancellationToken ct) =>
        PageAsync<Availability>(DefaultMaxPages, async (limit, offset) =>
        {
            var r = await Key(o => _client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = Site, RequestSessionTypeIds = [sessionTypeId], RequestStartDate = start, RequestEndDate = end,
                RequestLimit = limit, RequestOffset = offset,
            }, o, ct));
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        });

    /// <param name="staffView">Admin view: reads with the staff token (everything on the timetable).</param>
    public Task<Paged<MindbodyPublicApi.Models.Class>> ClassesAsync(DateTimeOffset start, DateTimeOffset end, IReadOnlyList<int>? classIds,
        string? clientId, bool staffView, bool schedulingWindow, int maxPages, CancellationToken ct) =>
        PageAsync<MindbodyPublicApi.Models.Class>(maxPages, async (limit, offset) =>
        {
            GetClassesOperationRequest Req(string auth) => new()
            {
                SiteId = Site, Authorization = auth, RequestStartDateTime = start, RequestEndDateTime = end,
                RequestClassIds = classIds, RequestClientId = clientId, RequestHideCanceledClasses = true,
                RequestSchedulingWindow = schedulingWindow ? true : null, RequestLimit = limit, RequestOffset = offset,
            };
            var r = staffView
                ? await Staff(auth => _client.ClassApi.GetClasses(Req(auth), cancellationToken: ct), ct)
                : await Key(o => _client.ClassApi.GetClasses(Req(""), o, ct));
            return (r.Classes, r.PaginationResponse?.TotalResults);
        });

    // ---------------------------------------------------------------- staff-token calls

    public Task<Paged<MindbodyPublicApi.Models.Staff>> StaffAsync(bool includeInactive, CancellationToken ct) =>
        PageAsync<MindbodyPublicApi.Models.Staff>(DefaultMaxPages, async (limit, offset) =>
        {
            var r = await Staff(auth => _client.StaffApi.GetStaff(new GetStaffOperationRequest
            {
                SiteId = Site, Authorization = auth, RequestIncludeInactive = includeInactive ? true : null,
                RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        });

    public async Task<IReadOnlyList<ClientDuplicate>> ClientDuplicatesAsync(string firstName, string lastName, string email, CancellationToken ct)
    {
        var r = await Staff(auth => _client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
        {
            SiteId = Site, Authorization = auth, RequestFirstName = firstName, RequestLastName = lastName, RequestEmail = email,
        }, cancellationToken: ct), ct);
        return r.ClientDuplicates ?? [];
    }

    public Task<AddClientResponse> AddClientAsync(AddClientRequest body, CancellationToken ct) =>
        Staff(auth => _client.ClientApi.AddClient(new AddClientOperationRequest { SiteId = Site, Authorization = auth, Body = body }, cancellationToken: ct), ct);

    public Task<Paged<VisitWithWaitlistInfo>> ClientScheduleAsync(string clientId, DateTimeOffset start, DateTimeOffset end, CancellationToken ct) =>
        PageAsync<VisitWithWaitlistInfo>(DefaultMaxPages, async (limit, offset) =>
        {
            var r = await Staff(auth => _client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = Site, Authorization = auth, RequestClientId = clientId, RequestStartDate = start, RequestEndDate = end,
                RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        });

    public Task<AddClientToClassResponse> AddClientToClassAsync(string clientId, int classId, CancellationToken ct) =>
        Staff(auth => _client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
        {
            SiteId = Site, Authorization = auth,
            Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId, SendEmail = false },
        }, cancellationToken: ct), ct);

    public Task<RemoveClientFromClassResponse> RemoveClientFromClassAsync(string clientId, int classId, int? visitId, CancellationToken ct) =>
        Staff(auth => _client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
        {
            SiteId = Site, Authorization = auth,
            Body = new RemoveClientFromClassRequest { ClientId = clientId, ClassId = classId, VisitId = visitId, SendEmail = false },
        }, cancellationToken: ct), ct);

    public Task<AddAppointmentResponse> AddAppointmentAsync(AddAppointmentRequest body, CancellationToken ct) =>
        Staff(auth => _client.AppointmentApi.AddAppointment(new AddAppointmentOperationRequest { SiteId = Site, Authorization = auth, Body = body }, cancellationToken: ct), ct);

    public Task<UpdateAppointmentResponse> CancelAppointmentAsync(long appointmentId, CancellationToken ct) =>
        Staff(auth => _client.AppointmentApi.UpdateAppointment(new UpdateAppointmentOperationRequest
        {
            SiteId = Site, Authorization = auth,
            Body = new UpdateAppointmentRequest { AppointmentId = appointmentId, Execute = "cancel", SendEmail = false },
        }, cancellationToken: ct), ct);

    public Task<Paged<Appointment>> StaffAppointmentsAsync(string clientId, DateTimeOffset start, DateTimeOffset end, CancellationToken ct) =>
        PageAsync<Appointment>(DefaultMaxPages, async (limit, offset) =>
        {
            var r = await Staff(auth => _client.AppointmentApi.GetStaffAppointments(new GetStaffAppointmentsOperationRequest
            {
                SiteId = Site, Authorization = auth, RequestClientId = clientId, RequestStartDate = start, RequestEndDate = end,
                RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: ct), ct);
            return (r.Appointments, r.PaginationResponse?.TotalResults);
        });
}
