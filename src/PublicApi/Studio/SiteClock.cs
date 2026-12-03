using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The studio's time zone. Mindbody times are wall-clock times of the site; the app answers with explicit offsets.</summary>
public sealed class SiteClock
{
    private const string CACHE_KEY = "studio:site-zone";

    private readonly IMemoryCache _cache;
    private readonly MindbodyGateway _gateway;
    private readonly TimeProvider _time;

    public SiteClock(IMemoryCache cache, MindbodyGateway gateway, TimeProvider? time = null)
    {
        _cache = cache;
        _gateway = gateway;
        _time = time ?? TimeProvider.System;
    }

    public DateTimeOffset UtcNow => _time.GetUtcNow();

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        if (_cache.TryGetValue(CACHE_KEY, out TimeZoneInfo? cached) && cached is not null) return cached;

        var name = await _gateway.GetSiteTimeZoneNameAsync(ct);
        var zone = Resolve(name);
        _cache.Set(CACHE_KEY, zone, TimeSpan.FromHours(6));
        return zone;
    }

    public async Task<DateOnly> TodayAsync(CancellationToken ct)
    {
        var zone = await GetZoneAsync(ct);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_time.GetUtcNow(), zone).DateTime);
    }

    public static TimeZoneInfo Resolve(string? name)
    {
        if (!string.IsNullOrWhiteSpace(name))
        {
            if (TryFind(name, out var z)) return z!;
            if (TimeZoneInfo.TryConvertWindowsIdToIanaId(name, out var iana) && TryFind(iana!, out z)) return z!;
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(name, out var win) && TryFind(win!, out z)) return z!;
        }
        throw new StudioException(503, "The studio's time zone could not be determined.");
    }

    private static bool TryFind(string id, out TimeZoneInfo? zone)
    {
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(id);
            return true;
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            zone = null;
            return false;
        }
    }

    /// <summary>Attach the site's offset to a wall-clock time (a gap time moves forward, an ambiguous time takes its first occurrence).</summary>
    public static DateTimeOffset FromWallClock(DateTime wallClock, TimeZoneInfo zone)
    {
        wallClock = DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wallClock)) wallClock = wallClock.AddHours(1);
        var offset = zone.IsAmbiguousTime(wallClock)
            ? zone.GetAmbiguousTimeOffsets(wallClock)[^1]
            : zone.GetUtcOffset(wallClock);
        return new DateTimeOffset(wallClock, offset);
    }

    /// <summary>Express a UTC instant in the site's offset.</summary>
    public static DateTimeOffset FromInstant(DateTimeOffset instant, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(instant, zone);
}
