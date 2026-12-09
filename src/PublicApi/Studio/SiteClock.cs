using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio's time zone, read from Mindbody (<c>GetSites</c>) and refreshed hourly. Mindbody sends class and availability times
/// as the studio's local wall-clock time without an offset; this turns them into instants with the right UTC offset.
/// </summary>
public sealed class SiteClock
{
    private static readonly TimeSpan Ttl = TimeSpan.FromHours(1);

    private readonly MindbodyGateway _gateway;
    private readonly ILogger<SiteClock> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _loadedUtc;

    public SiteClock(MindbodyGateway gateway, ILogger<SiteClock> logger)
    {
        _gateway = gateway;
        _logger = logger;
    }

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        if (_zone is { } fresh && DateTimeOffset.UtcNow - _loadedUtc < Ttl) return fresh;

        await _lock.WaitAsync(ct);
        try
        {
            if (_zone is { } again && DateTimeOffset.UtcNow - _loadedUtc < Ttl) return again;

            try
            {
                var response = await _gateway.CallAsync((token, c) => _gateway.Client.SiteApi.GetSites(new GetSitesOperationRequest
                {
                    Authorization = token,
                    RequestSiteIds = [_gateway.SiteIdNumber],
                }, _gateway.SiteHeader(), c), write: false, ct);

                var id = response.Sites?.FirstOrDefault(s => s.Id == _gateway.SiteIdNumber)?.TimeZone ?? response.Sites?.FirstOrDefault()?.TimeZone;
                if (string.IsNullOrWhiteSpace(id))
                    throw new StudioException(503, "The studio's time zone is not available right now.", "StudioTimeZone");

                _zone = Resolve(id);
                _loadedUtc = DateTimeOffset.UtcNow;
                return _zone;
            }
            catch (StudioException) when (_zone is not null)
            {
                // Keep serving the last known zone rather than failing every request because of one failed refresh.
                _logger.LogWarning("Could not refresh the studio time zone; using the previous value");
                return _zone;
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    private static TimeZoneInfo Resolve(string id)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new StudioException(503, "The studio's time zone is not available right now.", "StudioTimeZone", ex);
        }
    }

    public async Task<DateTime> NowLocalAsync(CancellationToken ct)
    {
        var zone = await GetZoneAsync(ct);
        return TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime;
    }

    /// <summary>Studio wall-clock time (as the SDK parsed it; its own offset is not meaningful) to an instant in the studio zone.</summary>
    public static DateTimeOffset Stamp(DateTimeOffset providerValue, TimeZoneInfo zone) => Stamp(providerValue.DateTime, zone);

    public static DateTimeOffset Stamp(DateTime wallClock, TimeZoneInfo zone)
    {
        var unspecified = DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified);
        // A time inside a spring-forward gap does not exist; move it forward so it still maps to a real instant.
        if (zone.IsInvalidTime(unspecified)) unspecified = unspecified.AddHours(1);
        return new DateTimeOffset(unspecified, zone.GetUtcOffset(unspecified));
    }
}
