using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>One page-walk result; IsComplete=false means the answer was cut short.</summary>
public record PagedResult<T>(List<T> Items, bool IsComplete, int TotalResults);

/// <summary>
/// The single place that talks to Mindbody: supplies the staff token, maps every SDK failure
/// to a <see cref="StudioException"/> and walks paged lists.
/// </summary>
public class MindbodyGateway
{
    public const int PageSize = 100;
    public const int MaxPages = 50;

    private readonly StaffTokenProvider _tokens;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly SemaphoreSlim _zoneGate = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTime _zoneAtUtc;

    public MindbodyGateway(MindbodyPublicApiClient client, StaffTokenProvider tokens,
        IOptions<MindbodySettings> settings, ILogger<MindbodyGateway> logger)
    {
        Client = client;
        _tokens = tokens;
        SiteId = settings.Value.SiteId!;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client { get; }
    public string SiteId { get; }

    /// <summary>Run a read. A 401 reissues the staff token once.</summary>
    public Task<T> ReadAsync<T>(string operation, Func<string, Task<T>> call, CancellationToken ct) =>
        RunAsync(operation, call, write: false, ct);

    /// <summary>Run a write: a failure after Mindbody may have acted surfaces as <see cref="StudioUnknownOutcomeException"/>.</summary>
    public Task<T> WriteAsync<T>(string operation, Func<string, Task<T>> call, CancellationToken ct) =>
        RunAsync(operation, call, write: true, ct);

    /// <summary>A read that takes no staff token (GetSites has no site header, so a site-bound token is refused).</summary>
    public async Task<T> ReadPublicAsync<T>(string operation, Func<Task<T>> call)
    {
        try
        {
            var result = await call();
            _logger.LogInformation("Mindbody {Operation} ok", operation);
            return result;
        }
        catch (SdkException ex)
        {
            throw Translate(operation, ex, write: false);
        }
    }

    private async Task<T> RunAsync<T>(string operation, Func<string, Task<T>> call, bool write, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            string? token = null;
            try
            {
                token = await _tokens.GetAsync(ct);
                var result = await call(token);
                _logger.LogInformation("Mindbody {Operation} ok", operation);
                return result;
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && token != null && attempt == 0)
            {
                // The staff token was refused (expired/revoked): nothing was done. Issue a new one and go again.
                _logger.LogWarning("Mindbody {Operation} refused the staff token, reissuing", operation);
                _tokens.Invalidate(token);
            }
            catch (Exception ex) when (ex is SdkException or InvalidOperationException)
            {
                throw Translate(operation, ex, write);
            }
        }
    }

    private StudioException Translate(string operation, Exception ex, bool write)
    {
        switch (ex)
        {
            case ResponseDeserializationException rde:
                _logger.LogError(ex, "Mindbody {Operation} returned an unreadable body ({Status})", operation, (int)rde.StatusCode);
                if ((int)rde.StatusCode is >= 200 and < 300)
                    return write
                        ? new StudioUnknownOutcomeException("The studio's answer could not be read; the outcome is not known yet. Please retry.", ex)
                        : new StudioException(HttpStatusCode.BadGateway, "The studio returned an answer that could not be read.", ex);
                return MapStatus(rde.StatusCode, "The studio rejected the request.", ex, write);
            case ApiException api:
            {
                var reason = ReasonOf(api);
                _logger.LogWarning("Mindbody {Operation} answered {Status}: {Reason}", operation, (int)api.StatusCode, reason);
                return MapStatus(api.StatusCode, reason, ex, write);
            }
            case SdkTimeoutException:
                _logger.LogError(ex, "Mindbody {Operation} timed out", operation);
                return write
                    ? new StudioUnknownOutcomeException("The studio did not answer in time; the outcome is not known yet. Please retry.", ex)
                    : new StudioException(HttpStatusCode.GatewayTimeout, "The studio did not answer in time.", ex);
            case SdkConnectionException:
                _logger.LogError(ex, "Mindbody {Operation} connection failed", operation);
                return write
                    ? new StudioUnknownOutcomeException("The studio could not be reached reliably; the outcome is not known yet. Please retry.", ex)
                    : new StudioException(HttpStatusCode.BadGateway, "The studio could not be reached.", ex);
            default: // AuthSchemeException, token problems
                _logger.LogError(ex, "Mindbody {Operation} failed before it could be sent", operation);
                return new StudioException(HttpStatusCode.BadGateway, "The studio integration is not available.", ex);
        }
    }

    private static StudioException MapStatus(HttpStatusCode status, string reason, Exception ex, bool write)
    {
        var code = (int)status;
        // Our own credentials or quota: the caller did nothing wrong.
        if (code is 401 or 403 or 429)
            return new StudioException(HttpStatusCode.ServiceUnavailable, "The studio is temporarily unavailable.", ex);
        if (code == 404) return new StudioException(HttpStatusCode.NotFound, reason, ex);
        if (code == 409) return new StudioException(HttpStatusCode.Conflict, reason, ex);
        if (code is >= 400 and < 500) return new StudioException(HttpStatusCode.UnprocessableEntity, reason, ex);
        if (write) return new StudioUnknownOutcomeException("The studio failed while processing the request; the outcome is not known yet. Please retry.", ex);
        return new StudioException(HttpStatusCode.BadGateway, "The studio is temporarily unavailable.", ex);
    }

    private static string ReasonOf(ApiException api)
    {
        if (api is ApiException<RawError> raw)
        {
            try
            {
                var m = raw.Error.ReadAsJson<ApiErrorResponseModel>()?.Error?.Message;
                if (!string.IsNullOrWhiteSpace(m)) return m!;
            }
            catch (Exception) { /* body is not the documented shape */ }
        }
        return "The studio rejected the request.";
    }

    /// <summary>Walk every page of a list. Stops at the page ceiling and says so via IsComplete.</summary>
    public async Task<PagedResult<TItem>> ReadAllAsync<TPage, TItem>(
        string operation,
        Func<string, int, int, Task<TPage>> fetch,
        Func<TPage, IReadOnlyList<TItem>?> items,
        Func<TPage, PaginationResponse?> pagination,
        CancellationToken ct)
    {
        var all = new List<TItem>();
        var total = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var offset = page * PageSize;
            var p = await ReadAsync(operation, t => fetch(t, PageSize, offset), ct);
            var batch = items(p) ?? Array.Empty<TItem>();
            all.AddRange(batch);
            total = pagination(p)?.TotalResults ?? all.Count;
            if (batch.Count == 0 || offset + batch.Count >= total)
                return new PagedResult<TItem>(all, true, total);
        }
        return new PagedResult<TItem>(all, false, total);
    }

    /// <summary>The studio's time zone (cached). Never falls back to UTC or the server's zone.</summary>
    public async Task<TimeZoneInfo> GetSiteZoneAsync(CancellationToken ct)
    {
        if (_zone != null && DateTime.UtcNow - _zoneAtUtc < TimeSpan.FromHours(6)) return _zone;
        await _zoneGate.WaitAsync(ct);
        try
        {
            if (_zone != null && DateTime.UtcNow - _zoneAtUtc < TimeSpan.FromHours(6)) return _zone;
            var response = await ReadPublicAsync("GetSites", () => Client.SiteApi.GetSites(new GetSitesOperationRequest
            {
                RequestSiteIds = new[] { int.Parse(SiteId) }
            }, new MindbodyPublicApi.Core.RequestOptions
            {
                // No token: a null value removes the header (an empty one is not a valid header value).
                Headers = new[] { new MindbodyPublicApi.Core.Models.HeaderParam("authorization", null) }
            }, ct));
            var name = response.Sites?.FirstOrDefault()?.TimeZone;
            if (string.IsNullOrWhiteSpace(name))
                throw new StudioException(HttpStatusCode.BadGateway, "The studio's time zone is not known.");
            try
            {
                _zone = TimeZoneInfo.FindSystemTimeZoneById(name);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                throw new StudioException(HttpStatusCode.BadGateway, "The studio's time zone could not be resolved.", ex);
            }
            _zoneAtUtc = DateTime.UtcNow;
            return _zone;
        }
        finally
        {
            _zoneGate.Release();
        }
    }
}

/// <summary>Site-local wall clock to instants with the site's UTC offset.</summary>
public static class SiteTime
{
    /// <summary>The SDK reads offset-less values as UTC; the digits are the site-local wall clock.</summary>
    public static DateTimeOffset FromSiteLocal(DateTimeOffset parsed, TimeZoneInfo zone) => FromSiteLocal(parsed.DateTime, zone);

    public static DateTimeOffset FromSiteLocal(DateTime wallClock, TimeZoneInfo zone)
    {
        var unspecified = DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified);
        return new DateTimeOffset(unspecified, zone.GetUtcOffset(unspecified));
    }

    public static DateTime ToSiteLocal(DateTimeOffset instant, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(instant, zone).DateTime;

    public static DateOnly Today(TimeZoneInfo zone) => DateOnly.FromDateTime(ToSiteLocal(DateTimeOffset.UtcNow, zone));

    /// <summary>
    /// A date as a query value. Mindbody reads the instant in the studio's zone and compares its date, so send
    /// the studio's local midnight (with its offset): a UTC midnight would land on the previous day.
    /// </summary>
    public static DateTimeOffset DateParam(DateOnly d, TimeZoneInfo zone) => FromSiteLocal(d.ToDateTime(TimeOnly.MinValue), zone);
}
