using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Everything that talks to Mindbody: token, error translation, paging, site time.</summary>
public partial class StudioService
{
    private const int PageSize = 100;
    private const int MaxPages = 50;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(25);
    private static readonly MindbodyPublicApi.Core.RequestOptions NoRetry = new() { MaxRetries = 0 };

    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenProvider _tokens;
    private readonly MindbodySettings _settings;
    private readonly ILogger<StudioService> _logger;
    private CancellationToken _caller;

    private string Site => _settings.SiteId!;

    /// <summary>Gives every call of one HTTP request a shared 25 second budget.</summary>
    private CancellationTokenSource Begin(CancellationToken caller)
    {
        _caller = caller;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(caller);
        cts.CancelAfter(Deadline);
        return cts;
    }

    private async Task<T> Call<T>(Func<string, Task<T>> operation, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            string? token = null;
            try
            {
                token = await _tokens.GetAsync(ct);
                return await operation(token);
            }
            catch (ApiException ex) when (attempt == 0 && ex.StatusCode == HttpStatusCode.Unauthorized && token is not null)
            {
                _tokens.Invalidate(token);
            }
            catch (Exception ex) when (ex is not StudioException)
            {
                throw Translate(ex);
            }
        }
    }

    private Exception Translate(Exception ex)
    {
        switch (ex)
        {
            case OperationCanceledException when _caller.IsCancellationRequested:
                return ex;
            case OperationCanceledException:
            case SdkTimeoutException:
                _logger.LogWarning("Studio call timed out");
                return new StudioException(504, "The studio did not answer in time.", true);
            case SdkConnectionException:
                _logger.LogWarning(ex, "Studio connection failed");
                return new StudioException(502, "The studio could not be reached.", true);
            case ApiException<MindbodyPublicApi.Errors.IssueTokenError> tokenError:
                _logger.LogError("Studio staff login refused with {Status}", (int)tokenError.StatusCode);
                return new StudioException(502, "The studio refused the application's staff login.");
            case ApiException api:
            {
                var (code, message) = ReadError(api);
                var status = (int)api.StatusCode;
                _logger.LogWarning("Studio refused with {Status} code {Code}: {Message}", status, code, message);
                var reason = string.IsNullOrWhiteSpace(message) ? "The studio could not carry out the request." : message!;
                if (!string.IsNullOrWhiteSpace(code))
                {
                    reason = $"{reason} ({code})";
                }

                if (status is 408 or 429 || status >= 500 || status < 300)
                {
                    return new StudioException(status == 429 ? 503 : 502, "The studio is not available right now. " + reason, true);
                }

                if (status == 401)
                {
                    return new StudioException(502, "The studio rejected the application's credentials.");
                }

                var mapped = status switch { 400 => 400, 404 => 404, 409 => 409, _ => 422 };
                return new StudioException(mapped, reason);
            }
            default:
                _logger.LogError(ex, "Unexpected studio failure");
                return new StudioException(502, "Unexpected studio failure.", true);
        }
    }

    private static (string? code, string? message) ReadError(ApiException api)
    {
        if (api is ApiException<RawError> raw)
        {
            try
            {
                var body = raw.Error.ReadAsJson<ApiErrorResponseModel>();
                return (body?.Error?.Code, body?.Error?.Message);
            }
            catch (Exception)
            {
                return (null, null);
            }
        }

        return (null, null);
    }

    /// <summary>Reads every page of a list; <c>partial</c> is true when a cap stopped the walk.</summary>
    private static async Task<(List<T> items, bool partial)> ReadAll<T>(
        Func<int, int, Task<(IReadOnlyList<T>? items, PaginationResponse? page)>> read, CancellationToken ct)
    {
        var all = new List<T>();
        for (var pageNo = 0; pageNo < MaxPages; pageNo++)
        {
            ct.ThrowIfCancellationRequested();
            var offset = pageNo * PageSize;
            var (items, page) = await read(PageSize, offset);
            var count = items?.Count ?? 0;
            if (items is not null)
            {
                all.AddRange(items);
            }

            var total = page?.TotalResults;
            if (count == 0 || (total.HasValue ? offset + count >= total.Value : count < PageSize))
            {
                return (all, false);
            }
        }

        return (all, true);
    }

    // ---- site time -------------------------------------------------------------------------

    private static readonly object ZoneLock = new();
    private static Func<DateTime, TimeSpan>? _zone;
    private static DateTime _zoneAtUtc;

    /// <summary>Offset of the studio's site at a given local date and time.</summary>
    private async Task<Func<DateTime, TimeSpan>> SiteOffsetAsync(CancellationToken ct)
    {
        lock (ZoneLock)
        {
            if (_zone is not null && DateTime.UtcNow - _zoneAtUtc < TimeSpan.FromHours(6))
            {
                return _zone;
            }
        }

        Func<DateTime, TimeSpan>? resolved = null;
        try
        {
            var sites = await Call(token => _client.SiteApi.GetSites(new MindbodyPublicApi.Requests.SiteApi.GetSitesOperationRequest
            {
                Authorization = token,
                RequestSiteIds = int.TryParse(Site, out var id) ? [id] : null,
            }, null, ct), ct);
            var name = sites.Sites?.FirstOrDefault()?.TimeZone;
            if (!string.IsNullOrWhiteSpace(name))
            {
                var tz = TimeZoneInfo.FindSystemTimeZoneById(name);
                resolved = local => tz.GetUtcOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogInformation("Site time zone not read from the sites list: {Message}", ex.Message);
        }

        if (resolved is null)
        {
            var fixedOffset = await ObservedAvailabilityOffsetAsync(ct);
            resolved = _ => fixedOffset;
        }

        lock (ZoneLock)
        {
            _zone = resolved;
            _zoneAtUtc = DateTime.UtcNow;
        }

        return resolved;
    }

    /// <summary>
    /// Bookable times are the one list the studio stamps with a real UTC offset, so when the site list does not
    /// give a zone, the offset on an availability is the site's current offset.
    /// </summary>
    private async Task<TimeSpan> ObservedAvailabilityOffsetAsync(CancellationToken ct)
    {
        var ids = (await SessionTypesAsync(ct)).Where(s => s.Id.HasValue && s.DefaultTimeLength > 0)
            .Select(s => s.Id!.Value).Take(50).ToList();
        if (ids.Count > 0)
        {
            var today = DateTime.UtcNow.Date;
            var response = await Call(token => _client.AppointmentApi.GetBookableItems(
                new MindbodyPublicApi.Requests.AppointmentApi.GetBookableItemsOperationRequest
                {
                    SiteId = Site,
                    Authorization = token,
                    RequestSessionTypeIds = ids,
                    RequestStartDate = new DateTimeOffset(today.AddHours(12), TimeSpan.Zero),
                    RequestEndDate = new DateTimeOffset(today.AddDays(14).AddHours(12), TimeSpan.Zero),
                    RequestLimit = 1,
                }, null, ct), ct);
            var first = response.Availabilities?.FirstOrDefault(a => a.StartDateTime.HasValue);
            if (first is not null)
            {
                return first.StartDateTime!.Value.Offset;
            }
        }

        throw new StudioException(503, "The studio's time zone could not be determined.");
    }

    private async Task<DateTime> SiteNowAsync(CancellationToken ct)
    {
        var zone = await SiteOffsetAsync(ct);
        var utc = DateTime.UtcNow;
        return utc + zone(utc);
    }

    private static DateTimeOffset At(Func<DateTime, TimeSpan> zone, DateTime local) =>
        new(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), zone(local));

    // ---- shared site reads ------------------------------------------------------------------

    private async Task<List<MindbodyPublicApi.Models.Location>> LocationsAsync(CancellationToken ct)
    {
        var (items, partial) = await ReadAll<MindbodyPublicApi.Models.Location>(async (limit, offset) =>
        {
            var r = await Call(t => _client.SiteApi.GetLocations(new MindbodyPublicApi.Requests.SiteApi.GetLocationsOperationRequest
            {
                SiteId = Site, Authorization = t, RequestLimit = limit, RequestOffset = offset,
            }, null, ct), ct);
            return (r.Locations, r.PaginationResponse);
        }, ct);
        if (partial)
        {
            throw new StudioException(503, "The studio's locations could not be fully read.");
        }

        return items;
    }

    private async Task<List<MindbodyPublicApi.Models.SessionType>> SessionTypesAsync(CancellationToken ct)
    {
        var (items, partial) = await ReadAll<MindbodyPublicApi.Models.SessionType>(async (limit, offset) =>
        {
            var r = await Call(t => _client.SiteApi.GetSessionTypes(new MindbodyPublicApi.Requests.SiteApi.GetSessionTypesOperationRequest
            {
                SiteId = Site, Authorization = t, RequestOnlineOnly = true, RequestLimit = limit, RequestOffset = offset,
            }, null, ct), ct);
            return (r.SessionTypes, r.PaginationResponse);
        }, ct);
        if (partial)
        {
            throw new StudioException(503, "The studio's session types could not be fully read.");
        }

        return items;
    }
}
