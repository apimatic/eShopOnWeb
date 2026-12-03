using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The studio site's time zone (read from Mindbody, refreshed hourly so setting/DST changes are seen).</summary>
public sealed class SiteClock
{
    private static readonly TimeSpan Refresh = TimeSpan.FromHours(1);

    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenProvider _tokens;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly ILogger<SiteClock> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _loadedAt = DateTimeOffset.MinValue;

    public SiteClock(MindbodyPublicApiClient client, StaffTokenProvider tokens,
        IOptionsMonitor<MindbodySettings> settings, ILogger<SiteClock> logger)
    {
        _client = client;
        _tokens = tokens;
        _settings = settings;
        _logger = logger;
    }

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        if (_zone != null && DateTimeOffset.UtcNow - _loadedAt < Refresh) return _zone;

        await _gate.WaitAsync(ct);
        try
        {
            if (_zone != null && DateTimeOffset.UtcNow - _loadedAt < Refresh) return _zone;
            try
            {
                var token = await _tokens.GetAsync(ct);
                var response = await _client.SiteApi.GetSites(new MindbodyPublicApi.Requests.SiteApi.GetSitesOperationRequest
                {
                    Authorization = token,
                    RequestSiteIds = [int.Parse(_settings.CurrentValue.SiteId!)],
                    // GetSites has no SiteId member; the staff token is bound to the site, so it is sent as a header.
                }, new MindbodyPublicApi.Core.RequestOptions
                {
                    Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("siteId", _settings.CurrentValue.SiteId)],
                }, ct);
                var tz = response.Sites?.Count > 0 ? response.Sites[0].TimeZone : null;
                if (string.IsNullOrWhiteSpace(tz))
                    throw new StudioException(502, "The studio's time zone is not available.");
                _zone = TimeZoneInfo.FindSystemTimeZoneById(tz);
                _loadedAt = DateTimeOffset.UtcNow;
                return _zone;
            }
            catch (Exception ex) when (ex is SdkException or TimeZoneNotFoundException or InvalidTimeZoneException or FormatException)
            {
                _logger.LogError(ex, "Could not load the studio time zone");
                if (_zone != null) return _zone; // keep serving the last known zone
                throw new StudioException(502, "The studio's time zone could not be determined.", ex);
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
