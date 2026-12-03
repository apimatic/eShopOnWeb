using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The studio site's time zone, cached.</summary>
public class SiteContext
{
    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenService _tokens;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private TimeZoneInfo? _zone;
    private DateTimeOffset _loadedAt;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public SiteContext(MindbodyPublicApiClient client, StaffTokenService tokens, IOptionsMonitor<MindbodySettings> settings)
    {
        _client = client;
        _tokens = tokens;
        _settings = settings;
    }

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        if (_zone != null && DateTimeOffset.UtcNow - _loadedAt < TimeSpan.FromHours(6)) return _zone;
        await _gate.WaitAsync(ct);
        try
        {
            if (_zone != null && DateTimeOffset.UtcNow - _loadedAt < TimeSpan.FromHours(6)) return _zone;
            var siteId = _settings.CurrentValue.SiteId!;
            MindbodyPublicApi.Models.GetSitesResponse resp;
            try
            {
                var token = await _tokens.GetAsync(ct);
                resp = await _client.SiteApi.GetSites(new GetSitesOperationRequest { Authorization = token },
                    new MindbodyPublicApi.Core.RequestOptions
                    {
                        // GetSites has no SiteId member; without the header Mindbody answers for another site.
                        Headers = new[] { new MindbodyPublicApi.Core.Models.HeaderParam("SiteId", siteId) },
                    }, ct);
            }
            catch (MindbodyPublicApi.Core.Exceptions.SdkException ex)
            {
                throw new StudioException(502, "The studio system is temporarily unavailable.", inner: ex);
            }
            var tzName = resp.Sites?.Count > 0 ? resp.Sites[0].TimeZone : null;
            if (tzName == null || !TryFind(tzName, out var zone))
                throw new StudioException(502, "The studio's time zone could not be determined.");
            _zone = zone;
            _loadedAt = DateTimeOffset.UtcNow;
            return zone;
        }
        finally { _gate.Release(); }
    }

    private static bool TryFind(string name, out TimeZoneInfo zone)
    {
        if (TimeZoneInfo.TryFindSystemTimeZoneById(name, out var z)) { zone = z!; return true; }
        if (TimeZoneInfo.TryConvertWindowsIdToIanaId(name, out var iana) && TimeZoneInfo.TryFindSystemTimeZoneById(iana!, out z)) { zone = z!; return true; }
        if (TimeZoneInfo.TryConvertIanaIdToWindowsId(name, out var win) && TimeZoneInfo.TryFindSystemTimeZoneById(win!, out z)) { zone = z!; return true; }
        zone = null!;
        return false;
    }
}
