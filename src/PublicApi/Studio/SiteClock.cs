using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio's time zone. Mindbody sends class/session times as local clock readings without an offset, and the SDK
/// attaches the offset of the machine it runs on - so the clock reading is the only trustworthy part, and it is
/// interpreted in the site's zone here. Every time returned to callers is an ISO-8601 date-time with the site's offset.
/// </summary>
public class SiteClock
{
    private static readonly TimeSpan Refresh = TimeSpan.FromHours(6);

    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenProvider _tokens;
    private readonly IOptionsMonitor<MindbodyOptions> _options;
    private readonly TimeProvider _time;
    private readonly ILogger<SiteClock> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _loaded;

    public SiteClock(MindbodyPublicApiClient client, StaffTokenProvider tokens, IOptionsMonitor<MindbodyOptions> options,
        ILogger<SiteClock> logger, TimeProvider? time = null)
    {
        _client = client;
        _tokens = tokens;
        _options = options;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public DateTimeOffset UtcNow => _time.GetUtcNow();

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        if (_zone is not null && _time.GetUtcNow() - _loaded < Refresh) return _zone;
        await _gate.WaitAsync(ct);
        try
        {
            if (_zone is not null && _time.GetUtcNow() - _loaded < Refresh) return _zone;
            try
            {
                _zone = await LoadAsync(ct);
                _loaded = _time.GetUtcNow();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (_zone is not null) return _zone; // keep serving the last known zone
                throw MindbodyErrors.Translate(ex, false, _logger);
            }
            return _zone;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<TimeZoneInfo> LoadAsync(CancellationToken ct)
    {
        var siteId = _options.CurrentValue.SiteId!;
        var token = await _tokens.GetAsync(ct);
        MindbodyPublicApi.Models.GetSitesResponse response;
        try
        {
            response = await _client.SiteApi.GetSites(new GetSitesOperationRequest
            {
                Authorization = token,
                RequestSiteIds = int.TryParse(siteId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? [id] : null,
            },
            // GetSites has no SiteId member on its request record, but Mindbody needs the header to match the token's site.
            new RequestOptions { Headers = [new HeaderParam("SiteId", siteId)] },
            ct);
        }
        catch (MindbodyPublicApi.Core.Exceptions.ApiException ex) when ((int)ex.StatusCode is 401 or 403)
        {
            _tokens.Invalidate(token);
            throw;
        }
        var zoneName = response.Sites?.Count > 0 ? response.Sites[0].TimeZone : null;
        if (string.IsNullOrWhiteSpace(zoneName))
            throw new StudioException(503, "The studio's time zone is not available.");
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(zoneName);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(zoneName, out var windowsId))
                return TimeZoneInfo.FindSystemTimeZoneById(windowsId);
            _logger.LogError(ex, "Cannot resolve the studio time zone '{Zone}'.", zoneName);
            throw new StudioException(503, "The studio's time zone could not be resolved.", ex);
        }
    }

    /// <summary>The instant a Mindbody clock reading denotes. The reading's own (machine) offset is ignored.</summary>
    public static DateTimeOffset ToInstant(DateTimeOffset wire, TimeZoneInfo zone) => LocalToWire(wire.DateTime, zone);

    /// <summary>Renders an instant as ISO-8601 with the site's offset on that date.</summary>
    public static string Format(DateTimeOffset instant, TimeZoneInfo zone)
        => TimeZoneInfo.ConvertTime(instant, zone).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    /// <summary>A site-local clock reading carrying the site's offset on that date.</summary>
    public static DateTimeOffset LocalToWire(DateTime siteLocal, TimeZoneInfo zone)
    {
        var local = DateTime.SpecifyKind(siteLocal, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, zone.IsInvalidTime(local) ? zone.BaseUtcOffset : zone.GetUtcOffset(local));
    }
}
