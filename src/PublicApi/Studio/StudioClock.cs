using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio's time zone (from Mindbody's site record, refreshed on a TTL, never for the process life)
/// and the conversions to and from it. Every time returned to the app carries a UTC offset.
/// </summary>
public sealed class StudioClock
{
    private static readonly TimeSpan Ttl = TimeSpan.FromHours(1);

    private readonly MindbodyGateway _gateway;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _loaded;

    public StudioClock(MindbodyGateway gateway, TimeProvider time)
    {
        _gateway = gateway;
        _time = time;
    }

    public DateTimeOffset UtcNow => _time.GetUtcNow();

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        var zone = _zone;
        if (zone != null && _time.GetUtcNow() - _loaded < Ttl)
            return zone;

        await _gate.WaitAsync(ct);
        try
        {
            if (_zone != null && _time.GetUtcNow() - _loaded < Ttl)
                return _zone;

            try
            {
                if (!int.TryParse(_gateway.SiteId, out var siteId))
                    throw new StudioException(424, "studio_unavailable", "The studio site is not configured correctly.");

                var response = await _gateway.CallAsync((token, c) => _gateway.Client.SiteApi.GetSites(
                    new GetSitesOperationRequest
                    {
                        RequestSiteIds = new[] { siteId },
                        Authorization = token,
                    },
                    // This operation's request record has no SiteId member, so without the header Mindbody
                    // answers for the default site and rejects a token issued for ours.
                    new MindbodyPublicApi.Core.RequestOptions
                    {
                        Hooks = new[] { MindbodyPublicApi.Core.Hooks.SdkHook.OnRequest((req, _) =>
                            req.Headers.TryAddWithoutValidation("SiteId", _gateway.SiteId)) },
                    }, cancellationToken: c), ct);

                var id = response.Sites?.FirstOrDefault()?.TimeZone;
                _zone = Resolve(id) ?? throw new StudioException(424, "studio_time_zone_unknown",
                    "The studio's time zone could not be determined.");
                _loaded = _time.GetUtcNow();
                return _zone;
            }
            catch (StudioException) when (_zone != null)
            {
                // Keep serving the last known zone when a refresh fails; the zone almost never changes.
                return _zone;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private static TimeZoneInfo? Resolve(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (TimeZoneNotFoundException) { }
        catch (InvalidTimeZoneException) { }
        if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var win))
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(win); } catch (Exception) { }
        }
        if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana))
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(iana); } catch (Exception) { }
        }
        return null;
    }

    /// <summary>An instant, expressed in the studio's zone with that moment's own UTC offset.</summary>
    public static DateTimeOffset ToStudio(DateTimeOffset instant, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(instant, zone);

    /// <summary>
    /// A time Mindbody returned (class, visit, appointment or availability). The API sends the studio's own wall-clock
    /// reading with no offset, which the SDK labels UTC; the reading is the studio-local time, so it is placed in
    /// the studio's zone here and nowhere else. If Mindbody turns out to send true instants, only this method changes.
    /// </summary>
    public static DateTimeOffset FromProvider(DateTimeOffset value, TimeZoneInfo zone) => FromWallClock(value.DateTime, zone);

    /// <summary>A wall-clock time in the studio's zone as an instant with the right offset (DST aware).</summary>
    public static DateTimeOffset FromWallClock(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }
}
