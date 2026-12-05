using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio's time zone, read from Mindbody (the site's <c>TimeZone</c>). Mindbody class and
/// appointment times are the site's wall-clock time with no UTC offset; every time the app returns is
/// that wall-clock time with the site's offset for that instant. The zone is refreshed periodically so a
/// long-running process follows a change.
/// </summary>
public class SiteClock
{
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromHours(6);

    private readonly MindbodyGateway _gateway;
    private readonly IOptionsMonitor<MindbodyOptions> _options;
    private readonly ILogger<SiteClock> _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _loadedAt;

    public SiteClock(MindbodyGateway gateway, IOptionsMonitor<MindbodyOptions> options, ILogger<SiteClock> logger)
    {
        _gateway = gateway;
        _options = options;
        _logger = logger;
        _time = TimeProvider.System;
    }

    public DateTimeOffset UtcNow => _time.GetUtcNow();

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        if (_zone is not null && _time.GetUtcNow() - _loadedAt < RefreshEvery)
            return _zone;

        await _lock.WaitAsync(ct);
        try
        {
            if (_zone is not null && _time.GetUtcNow() - _loadedAt < RefreshEvery)
                return _zone;
            try
            {
                var zone = await _gateway.GetSiteTimeZoneAsync(ct);
                _zone = zone;
                _loadedAt = _time.GetUtcNow();
            }
            catch (StudioException) when (_zone is not null)
            {
                // keep serving with the last known zone; try again on the next call
                _logger.LogWarning("Could not refresh the studio time zone; using the last known zone {Zone}", _zone.Id);
                _loadedAt = _time.GetUtcNow() - RefreshEvery + TimeSpan.FromMinutes(1);
            }
            return _zone ?? throw StudioException.Unavailable("The studio's time zone is not available.");
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<DateOnly> TodayAsync(CancellationToken ct)
    {
        var zone = await GetZoneAsync(ct);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_time.GetUtcNow(), zone).DateTime);
    }

    /// <summary>The site wall-clock time as a date-time carrying the site's offset at that moment.</summary>
    public static DateTimeOffset ToSite(DateTime wallClock, TimeZoneInfo zone)
    {
        var unspecified = DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(unspecified))
            unspecified = unspecified.AddHours(1);
        return new DateTimeOffset(unspecified, zone.GetUtcOffset(unspecified));
    }

    /// <summary>An instant expressed in the site's zone.</summary>
    public static DateTimeOffset InstantToSite(DateTimeOffset instant, TimeZoneInfo zone)
        => TimeZoneInfo.ConvertTime(instant, zone);

    /// <summary>Wall-clock midnight of a date, as the site's date-time.</summary>
    public static DateTimeOffset StartOfDay(DateOnly date, TimeZoneInfo zone)
        => ToSite(date.ToDateTime(TimeOnly.MinValue), zone);
}
