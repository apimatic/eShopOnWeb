using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio's wall clock. Mindbody sends site-local times with no UTC offset, and the SDK stamps them with
/// the offset of the machine it runs on - so the offset it shows is never trusted: the wall-clock reading is
/// kept and given the offset the site's own time zone has at that moment (daylight saving included).
/// </summary>
public sealed class SiteOffsets
{
    private readonly TimeZoneInfo _zone;

    public SiteOffsets(TimeZoneInfo zone) => _zone = zone;

    private static DateTime Unspecified(DateTime d) => DateTime.SpecifyKind(d, DateTimeKind.Unspecified);

    public bool IsValidLocal(DateTime local) => !_zone.IsInvalidTime(Unspecified(local));

    /// <summary>A site-local wall-clock time as an instant with the site's offset at that time.</summary>
    public DateTimeOffset At(DateTime local) => new(Unspecified(local), _zone.GetUtcOffset(Unspecified(local)));

    /// <summary>A time Mindbody sent: its wall-clock reading is site-local, whatever offset the SDK stamped.</summary>
    public DateTimeOffset FromMindbody(DateTimeOffset sent) => At(sent.DateTime);

    /// <summary>Converts a real instant to site-local time.</summary>
    public DateTimeOffset ToSite(DateTimeOffset instant) => TimeZoneInfo.ConvertTime(instant, _zone);
}

/// <summary>Finds the site's time zone and re-reads it now and then, so a process that runs for weeks follows changes.</summary>
public sealed class SiteClock
{
    private static readonly TimeSpan Ttl = TimeSpan.FromHours(6);

    private readonly MindbodyGateway _gateway;
    private readonly TimeProvider _time;
    private readonly ILogger<SiteClock> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private SiteOffsets? _cached;
    private DateTimeOffset _loaded;

    public SiteClock(MindbodyGateway gateway, TimeProvider time, ILogger<SiteClock> logger)
    {
        _gateway = gateway;
        _time = time;
        _logger = logger;
    }

    public async Task<SiteOffsets> GetAsync(CancellationToken ct)
    {
        if (_cached != null && _time.GetUtcNow() - _loaded < Ttl) return _cached;

        await _gate.WaitAsync(ct);
        try
        {
            if (_cached != null && _time.GetUtcNow() - _loaded < Ttl) return _cached;
            try
            {
                var id = await _gateway.GetSiteTimeZone(ct);
                if (string.IsNullOrWhiteSpace(id) || !TryFindZone(id, out var zone))
                {
                    _logger.LogError("Site time zone '{Zone}' is not usable", id);
                    throw new StudioException(503, "The studio's time zone could not be determined.");
                }
                _cached = new SiteOffsets(zone);
                _loaded = _time.GetUtcNow();
            }
            catch (StudioException) when (_cached != null)
            {
                // Keep the last known zone rather than fail every request while Mindbody hiccups.
                _loaded = _time.GetUtcNow() - Ttl + TimeSpan.FromMinutes(5);
            }
            return _cached!;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool TryFindZone(string id, out TimeZoneInfo zone)
    {
        try { zone = TimeZoneInfo.FindSystemTimeZoneById(id); return true; }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            zone = TimeZoneInfo.Utc;
            return TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var win) && TryFindZone(win, out zone);
        }
    }
}