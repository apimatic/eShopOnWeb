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

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The one place that talks to the Mindbody SDK: staff token, site id, paging walks, site time zone and
/// translation of SDK failures into <see cref="StudioException"/>.
/// </summary>
public sealed class MindbodyGateway
{
    /// <summary>Total time one request may spend on the studio.</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(25);

    private const int PageSize = 100;
    private const int MaxPages = 200;
    private static readonly TimeSpan TokenRefreshMargin = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan SiteTtl = TimeSpan.FromHours(1);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly ILogger<MindbodyGateway> _logger;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;

    private readonly SemaphoreSlim _siteLock = new(1, 1);
    private TimeZoneInfo? _siteZone;
    private DateTimeOffset _siteZoneLoaded;

    public MindbodyGateway(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings,
        ILogger<MindbodyGateway> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    public MindbodyPublicApiClient Client => _client;

    public string SiteId => _settings.SiteId!;

    /// <summary>Runs <paramref name="work"/> under the request budget, linked to the caller's cancellation.</summary>
    public async Task<T> BoundedAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken requestAborted)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new StudioException(504, "The studio did not answer in time.", transport: true);
        }
    }

    /// <summary>The staff token, issued once and re-issued before it expires (single flight).</summary>
    public async Task<string> TokenAsync(CancellationToken ct)
    {
        if (_token is { } t && DateTimeOffset.UtcNow < _tokenExpires - TokenRefreshMargin)
        {
            return t;
        }

        await _tokenLock.WaitAsync(ct);
        try
        {
            if (_token is { } t2 && DateTimeOffset.UtcNow < _tokenExpires - TokenRefreshMargin)
            {
                return t2;
            }

            var response = await TranslateAsync(() => _client.UserToken.IssueToken(
                new MindbodyPublicApi.Requests.UserToken.IssueTokenRequest
                {
                    SiteId = SiteId,
                    Body = new MindbodyPublicApi.Models.IssueRequest
                    {
                        Username = _settings.Username,
                        Password = _settings.Password,
                    },
                }, cancellationToken: ct), "issue the studio token");

            if (string.IsNullOrEmpty(response.AccessToken))
            {
                throw new StudioException(502, "The studio did not issue an access token.");
            }

            _token = response.AccessToken;
            _tokenExpires = response.Expires ?? DateTimeOffset.UtcNow.AddHours(23);
            _logger.LogWarning("Studio staff token issued; expires {Expires}", _tokenExpires);
            return _token;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private void InvalidateToken()
    {
        _token = null;
    }

    /// <summary>Calls the studio with the staff token, translating every failure.</summary>
    public async Task<T> CallAsync<T>(Func<string, CancellationToken, Task<T>> call, string what, CancellationToken ct)
    {
        var token = await TokenAsync(ct);
        return await TranslateAsync(() => call(token, ct), what);
    }

    /// <summary>Walks every page of a list; fails rather than returning a partial list.</summary>
    public async Task<List<T>> WalkAsync<T>(
        Func<int, int, CancellationToken, Task<(IReadOnlyList<T>? Items, int? Total)>> fetchPage,
        string what, CancellationToken ct)
    {
        var all = new List<T>();
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var (items, total) = await fetchPage(offset, PageSize, ct);
            var count = items?.Count ?? 0;
            if (items != null)
            {
                all.AddRange(items);
            }

            offset += count;
            if (count == 0 || (total.HasValue && offset >= total.Value))
            {
                return all;
            }
        }

        throw new StudioException(502, $"The studio returned too many pages while trying to {what}.");
    }

    /// <summary>The studio's time zone (cached, refreshed hourly).</summary>
    public async Task<TimeZoneInfo> SiteZoneAsync(CancellationToken ct)
    {
        if (_siteZone != null && DateTimeOffset.UtcNow - _siteZoneLoaded < SiteTtl)
        {
            return _siteZone;
        }

        await _siteLock.WaitAsync(ct);
        try
        {
            if (_siteZone != null && DateTimeOffset.UtcNow - _siteZoneLoaded < SiteTtl)
            {
                return _siteZone;
            }

            var sites = await CallAsync((token, c) => _client.SiteApi.GetSites(
                new MindbodyPublicApi.Requests.SiteApi.GetSitesOperationRequest
                {
                    RequestSiteIds = new[] { int.Parse(SiteId, System.Globalization.CultureInfo.InvariantCulture) },
                    Authorization = token,
                },
                // GetSites has no SiteId member on its request record, yet the studio refuses it without the header.
                new MindbodyPublicApi.Core.RequestOptions
                {
                    Headers = new[] { new MindbodyPublicApi.Core.Models.HeaderParam("SiteId", SiteId) },
                },
                c), "read the studio site", ct);

            var id = sites.Sites?.Count > 0 ? sites.Sites[0].TimeZone : null;
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new StudioException(502, "The studio did not report its time zone.");
            }

            try
            {
                _siteZone = TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                throw new StudioException(502, "The studio's time zone is not recognised.", ex);
            }

            _siteZoneLoaded = DateTimeOffset.UtcNow;
            return _siteZone;
        }
        finally
        {
            _siteLock.Release();
        }
    }

    /// <summary>
    /// Studio date-times arrive without an offset (site local); the SDK reads them as if UTC, so the
    /// wall-clock reading is what counts. Re-attach the site offset.
    /// </summary>
    public static DateTimeOffset FromSiteWall(DateTimeOffset sdkValue, TimeZoneInfo zone)
        => FromSiteWall(sdkValue.DateTime, zone);

    public static DateTimeOffset FromSiteWall(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall))
        {
            wall = wall.AddHours(1);
        }

        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    /// <summary>A site-local wall clock, as the DateTimeOffset the SDK serialises to the studio.</summary>
    public static DateTimeOffset ToWire(DateTime wall)
        => new(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero);

    /// <summary>Today's date in the studio's time zone.</summary>
    public async Task<DateOnly> TodayAsync(CancellationToken ct)
    {
        var zone = await SiteZoneAsync(ct);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);
    }

    public async Task<T> TranslateAsync<T>(Func<Task<T>> call, string what)
    {
        try
        {
            return await call();
        }
        catch (ApiException<RawError> ex)
        {
            throw FromProviderError(ex.StatusCode, ex.Error, ex, what);
        }
        catch (ResponseDeserializationException ex)
        {
            if ((int)ex.StatusCode >= 400)
            {
                throw FromProviderError(ex.StatusCode, null, ex, what);
            }

            throw new StudioException(502,
                $"The studio returned a response that could not be read while trying to {what}.", ex, transport: true);
        }
        catch (ApiException ex)
        {
            throw FromProviderError(ex.StatusCode, null, ex, what);
        }
        catch (SdkConnectionException ex)
        {
            _logger.LogWarning(ex, "Studio connection failure while trying to {What}", what);
            throw new StudioException(
                ex is SdkTimeoutException ? 504 : 502,
                $"The studio could not be reached while trying to {what}.", ex, transport: true);
        }
        catch (AuthSchemeException ex)
        {
            _logger.LogError(ex, "Studio credentials are not usable");
            throw new StudioException(502, "The studio is not available right now.", ex);
        }
    }

    private StudioException FromProviderError(System.Net.HttpStatusCode code, RawError? raw, Exception inner, string what)
    {
        var status = (int)code;
        string? providerCode = null;
        string? message = null;
        try
        {
            var body = raw?.ReadAsString();
            if (!string.IsNullOrWhiteSpace(body))
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("Error", out var err) &&
                    err.ValueKind == JsonValueKind.Object)
                {
                    message = err.TryGetProperty("Message", out var m) ? m.GetString() : null;
                    providerCode = err.TryGetProperty("Code", out var c) ? c.GetString() : null;
                }
            }
        }
        catch (JsonException)
        {
            // body is not the documented shape; the status still decides.
        }

        _logger.LogInformation("Studio refused while trying to {What}: HTTP {Status} code {Code}", what, status, providerCode);

        if (status == 401)
        {
            InvalidateToken();
        }

        // Our credentials or our quota: the caller did nothing wrong and cannot fix it.
        if (status is 401 or 403)
        {
            return new StudioException(502, "The studio is not available right now.", inner);
        }

        if (status == 429)
        {
            return new StudioException(503, "The studio is busy; try again shortly.", inner);
        }

        if (status is >= 400 and < 500)
        {
            return new StudioException(status == 404 ? 404 : 400,
                string.IsNullOrWhiteSpace(message) ? $"The studio refused to {what}." : message, inner);
        }

        return new StudioException(502, $"The studio failed while trying to {what}.", inner);
    }
}
