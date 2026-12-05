using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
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

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The outcome of a Mindbody write is unknown: it may or may not have been applied.</summary>
public class MindbodyUnknownOutcomeException : StudioException
{
    public MindbodyUnknownOutcomeException(string message, Exception inner)
        : base(HttpStatusCode.GatewayTimeout, message, inner) { }
}

public sealed record Paged<T>(IReadOnlyList<T> Items, bool IsComplete, int TotalResults);

/// <summary>
/// The one place that calls Mindbody: adds the site id and the staff token, refreshes a rejected token
/// once, and translates every SDK failure into a <see cref="StudioException"/>.
/// </summary>
public class MindbodyGateway
{
    private const int PageSize = 100;
    private const int MaxPages = 50;
    private static readonly RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenProvider _tokens;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<MindbodyGateway> _logger;
    private volatile TimeZoneInfo? _siteZone;

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens,
        IOptionsMonitor<MindbodySettings> settings, ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _tokens = tokens;
        _settings = settings;
        _logger = logger;
    }

    private string SiteId => _settings.CurrentValue.SiteId!;

    // ---------------------------------------------------------------- site

    public async Task<TimeZoneInfo> GetSiteZoneAsync(CancellationToken ct)
    {
        if (_siteZone is { } cached) return cached;
        var site = await CallAsync(token => _client.SiteApi.GetSites(
            new GetSitesOperationRequest { Authorization = token, RequestSiteIds = [int.Parse(SiteId)] },
            new RequestOptions { Headers = [new HeaderParam("SiteId", SiteId)] }, ct), ct);
        var id = site.Sites?.FirstOrDefault()?.TimeZone;
        if (string.IsNullOrWhiteSpace(id))
            throw new StudioException(HttpStatusCode.BadGateway, "The studio's time zone is not available.");
        try
        {
            return _siteZone = TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new StudioException(HttpStatusCode.BadGateway, "The studio's time zone is not recognised.", ex);
        }
    }

    /// <summary>
    /// Mindbody reads a date argument as an instant and takes its date in the studio's time zone, so a day is
    /// asked for with the studio-local midnight of that day (the SDK sends it as UTC).
    /// </summary>
    private async Task<DateTimeOffset> DayAsync(DateOnly day, CancellationToken ct)
    {
        var zone = await GetSiteZoneAsync(ct);
        var wall = day.ToDateTime(TimeOnly.MinValue);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    public async Task<Paged<Location>> GetLocationsAsync(CancellationToken ct) =>
        await ReadAllAsync(async offset =>
        {
            var r = await CallAsync(t => _client.SiteApi.GetLocations(new GetLocationsOperationRequest
            { SiteId = SiteId, Authorization = t, RequestLimit = PageSize, RequestOffset = offset }, null, ct), ct);
            return (r.Locations, r.PaginationResponse?.TotalResults);
        });

    public async Task<Paged<SessionType>> GetSessionTypesAsync(CancellationToken ct) =>
        await ReadAllAsync(async offset =>
        {
            var r = await CallAsync(t => _client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = SiteId, Authorization = t, RequestOnlineOnly = true,
                RequestLimit = PageSize, RequestOffset = offset
            }, null, ct), ct);
            return (r.SessionTypes, r.PaginationResponse?.TotalResults);
        });

    // ------------------------------------------------------------- classes

    /// <summary>Classes whose date is within [fromDate, toDate] (Mindbody compares dates only).</summary>
    public async Task<Paged<Class>> GetClassesAsync(DateOnly fromDate, DateOnly toDate, IReadOnlyList<int>? classIds,
        bool hideCanceled, bool schedulingWindow, CancellationToken ct)
    {
        var start = await DayAsync(fromDate, ct);
        var end = await DayAsync(toDate, ct);
        return await ReadAllAsync(async offset =>
        {
            var r = await CallAsync(t => _client.ClassApi.GetClasses(new GetClassesOperationRequest
            {
                SiteId = SiteId, Authorization = t,
                RequestStartDateTime = start,
                RequestEndDateTime = end,
                RequestClassIds = classIds,
                RequestHideCanceledClasses = hideCanceled,
                RequestSchedulingWindow = schedulingWindow,
                RequestLimit = PageSize, RequestOffset = offset
            }, null, ct), ct);
            return (r.Classes, r.PaginationResponse?.TotalResults);
        });
    }

    public async Task<GetActiveSessionTimesResponse> GetActiveSessionTimesAsync(int sessionTypeId, CancellationToken ct) =>
        await CallAsync(t => _client.AppointmentApi.GetActiveSessionTimes(new GetActiveSessionTimesOperationRequest
        {
            SiteId = SiteId, Authorization = t, RequestSessionTypeIds = [sessionTypeId], RequestLimit = PageSize
        }, null, ct), ct);

    public async Task<Paged<Availability>> GetBookableItemsAsync(int sessionTypeId, DateOnly date, long? staffId,
        int? locationId, bool includeResources, CancellationToken ct)
    {
        var day = await DayAsync(date, ct);
        return await ReadAllAsync(async offset =>
        {
            var r = await CallAsync(t => _client.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = SiteId, Authorization = t, RequestSessionTypeIds = [sessionTypeId],
                RequestStartDate = day, RequestEndDate = day,
                RequestStaffIds = staffId is { } s ? [s] : null,
                RequestLocationIds = locationId is { } l ? [l] : null,
                RequestIncludeResourceAvailability = includeResources ? true : null,
                RequestLimit = PageSize, RequestOffset = offset
            }, null, ct), ct);
            return (r.Availabilities, r.PaginationResponse?.TotalResults);
        });
    }

    // ------------------------------------------------------------- clients

    public async Task<IReadOnlyList<string>> GetRequiredClientFieldsAsync(CancellationToken ct)
    {
        var r = await CallAsync(t => _client.ClientApi.GetRequiredClientFields(
            new GetRequiredClientFieldsRequest { SiteId = SiteId, Authorization = t }, null, ct), ct);
        return r.RequiredClientFields ?? [];
    }

    public async Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken ct)
    {
        var r = await CallAsync(t => _client.ClientApi.GetClientReferralTypes(
            new GetClientReferralTypesOperationRequest { SiteId = SiteId, Authorization = t }, null, ct), ct);
        return r.ReferralTypes ?? [];
    }

    public async Task<IReadOnlyList<ClientDuplicate>> GetClientDuplicatesAsync(string first, string last, string? email,
        CancellationToken ct)
    {
        var r = await CallAsync(t => _client.ClientApi.GetClientDuplicates(new GetClientDuplicatesOperationRequest
        {
            SiteId = SiteId, Authorization = t, RequestFirstName = first, RequestLastName = last, RequestEmail = email,
            RequestLimit = PageSize
        }, null, ct), ct);
        return r.ClientDuplicates ?? [];
    }

    public Task<AddClientResponse> AddClientAsync(AddClientRequest body, CancellationToken ct) =>
        CallWriteAsync("add client", t => _client.ClientApi.AddClient(
            new AddClientOperationRequest { SiteId = SiteId, Authorization = t, Body = body }, NoRetry, ct), ct);

    /// <summary>The client's visits (classes and appointments) from one day before to one day after the date.</summary>
    public async Task<IReadOnlyList<VisitWithWaitlistInfo>> GetClientScheduleAsync(string clientId, DateOnly around,
        CancellationToken ct)
    {
        var scheduleFrom = await DayAsync(around.AddDays(-1), ct);
        var scheduleTo = await DayAsync(around.AddDays(1), ct);
        var all = await ReadAllAsync(async offset =>
        {
            var r = await CallAsync(t => _client.ClientApi.GetClientSchedule(new GetClientScheduleOperationRequest
            {
                SiteId = SiteId, Authorization = t, RequestClientId = clientId,
                RequestStartDate = scheduleFrom,
                RequestEndDate = scheduleTo,
                RequestLimit = PageSize, RequestOffset = offset
            }, null, ct), ct);
            return (r.Visits, r.PaginationResponse?.TotalResults);
        });
        if (!all.IsComplete)
            throw new StudioException(HttpStatusCode.ServiceUnavailable, "The client's schedule could not be read completely.");
        return all.Items;
    }

    // -------------------------------------------------------------- writes

    public Task<AddClientToClassResponse> AddClientToClassAsync(string clientId, int classId, CancellationToken ct) =>
        CallWriteAsync("book class", t => _client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
        {
            SiteId = SiteId, Authorization = t,
            Body = new AddClientToClassRequest { ClientId = clientId, ClassId = classId }
        }, NoRetry, ct), ct);

    public Task<RemoveClientFromClassResponse> RemoveClientFromClassAsync(string clientId, int classId, long? visitId,
        CancellationToken ct) =>
        CallWriteAsync("cancel class", t => _client.ClassApi.RemoveClientFromClass(new RemoveClientFromClassOperationRequest
        {
            SiteId = SiteId, Authorization = t,
            Body = new RemoveClientFromClassRequest
            { ClientId = clientId, ClassId = classId, VisitId = visitId is { } v ? checked((int)v) : null }
        }, NoRetry, ct), ct);

    public Task<AddAppointmentResponse> AddAppointmentAsync(AddAppointmentRequest body, CancellationToken ct) =>
        CallWriteAsync("book appointment", t => _client.AppointmentApi.AddAppointment(
            new AddAppointmentOperationRequest { SiteId = SiteId, Authorization = t, Body = body }, NoRetry, ct), ct);

    public Task<UpdateAppointmentResponse> CancelAppointmentAsync(long appointmentId, CancellationToken ct) =>
        CallWriteAsync("cancel appointment", t => _client.AppointmentApi.UpdateAppointment(
            new UpdateAppointmentOperationRequest
            {
                SiteId = SiteId, Authorization = t,
                Body = new UpdateAppointmentRequest { AppointmentId = appointmentId, Execute = "cancel" }
            }, NoRetry, ct), ct);

    // ---------------------------------------------------------------- staff

    public async Task<Paged<Staff>> GetStaffAsync(CancellationToken ct) =>
        await ReadAllAsync(async offset =>
        {
            var r = await CallAsync(t => _client.StaffApi.GetStaff(new GetStaffOperationRequest
            { SiteId = SiteId, Authorization = t, RequestLimit = PageSize, RequestOffset = offset }, null, ct), ct);
            return (r.StaffMembers, r.PaginationResponse?.TotalResults);
        });

    // ------------------------------------------------------------- plumbing

    private static async Task<Paged<T>> ReadAllAsync<T>(
        Func<int, Task<(IReadOnlyList<T>? Items, int? Total)>> fetch)
    {
        var items = new List<T>();
        int? total = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var (batch, t) = await fetch(items.Count);
            total ??= t;
            if (batch is null || batch.Count == 0)
                return new Paged<T>(items, true, total ?? items.Count);
            items.AddRange(batch);
            if (total is { } all && items.Count >= all)
                return new Paged<T>(items, true, all);
        }
        return new Paged<T>(items, false, total ?? items.Count);
    }

    private async Task<T> CallWriteAsync<T>(string what, Func<string, Task<T>> op, CancellationToken ct)
    {
        try
        {
            return await CallAsync(op, ct);
        }
        catch (MindbodyUnknownOutcomeException ex)
        {
            _logger.LogWarning(ex, "Mindbody write '{Operation}' ended with an unknown outcome", what);
            throw;
        }
    }

    /// <summary>Runs one Mindbody call with the staff token; a rejected token is replaced once.</summary>
    private async Task<T> CallAsync<T>(Func<string, Task<T>> op, CancellationToken ct)
    {
        var token = await GetTokenAsync(ct);
        try
        {
            return await Translate(() => op(token));
        }
        catch (MindbodyAuthRejected)
        {
            _tokens.Invalidate(token);
            token = await GetTokenAsync(ct);
            try
            {
                return await Translate(() => op(token));
            }
            catch (MindbodyAuthRejected again)
            {
                _logger.LogError("Mindbody rejected a freshly issued staff token (HTTP {Status})", (int)again.MindbodyStatus);
                throw new StudioException(HttpStatusCode.BadGateway, "The studio service refused our credentials.");
            }
        }
    }

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        try
        {
            return await _tokens.GetAsync(ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not obtain a Mindbody staff token");
            if (ex is SdkTimeoutException or SdkConnectionException)
                throw new StudioException(HttpStatusCode.GatewayTimeout, "The studio service did not answer.", ex);
            throw new StudioException(HttpStatusCode.ServiceUnavailable, "The studio service is not available.", ex);
        }
    }

    private sealed class MindbodyAuthRejected : StudioException
    {
        public MindbodyAuthRejected(HttpStatusCode status) : base(HttpStatusCode.BadGateway, "rejected") =>
            MindbodyStatus = status;
        public HttpStatusCode MindbodyStatus { get; }
    }

    private async Task<T> Translate<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (ApiException<RawError> ex)
        {
            throw Map(ex.StatusCode, ex.Error, ex);
        }
        catch (ResponseDeserializationException ex)
        {
            // 2xx: the call may have succeeded and the result is unreadable -> outcome unknown.
            if ((int)ex.StatusCode is >= 200 and < 300)
                throw new MindbodyUnknownOutcomeException("The studio service answered with an unreadable response.", ex);
            throw Map(ex.StatusCode, null, ex);
        }
        catch (ApiException ex)
        {
            throw Map(ex.StatusCode, null, ex);
        }
        catch (SdkTimeoutException ex)
        {
            throw new MindbodyUnknownOutcomeException("The studio service did not answer in time.", ex);
        }
        catch (SdkConnectionException ex)
        {
            throw new MindbodyUnknownOutcomeException("The studio service could not be reached.", ex);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Mindbody credentials are not usable");
            throw new StudioException(HttpStatusCode.ServiceUnavailable, "The studio service is not configured.", ex);
        }
    }

    private StudioException Map(HttpStatusCode status, RawError? raw, Exception inner)
    {
        var code = (int)status;
        string? message = null, errorCode = null;
        if (raw is not null)
        {
            try
            {
                var body = raw.ReadAsJson<ApiErrorResponseModel>();
                message = body?.Error?.Message;
                errorCode = body?.Error?.Code;
            }
            catch (Exception)
            {
                // the body is not the documented error shape; fall through to a generic reason
            }
        }
        _logger.LogWarning("Mindbody answered HTTP {Status} (code {Code}): {Message}", code, errorCode, message);

        if (code is 401 or 403) return new MindbodyAuthRejected(status);
        if (code == 429) return new StudioException(HttpStatusCode.ServiceUnavailable, "The studio service is busy; try again shortly.", inner);
        if (code is >= 400 and < 500)
        {
            var reason = string.IsNullOrWhiteSpace(message) ? "The studio rejected the request." : message!.Trim();
            var mapped = status == HttpStatusCode.NotFound ? HttpStatusCode.NotFound : HttpStatusCode.BadRequest;
            return new StudioException(mapped, reason, inner);
        }
        return new StudioException(HttpStatusCode.BadGateway, "The studio service failed to process the request.", inner);
    }
}
