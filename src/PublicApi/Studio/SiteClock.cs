using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio's time zone and every conversion between Mindbody times and the offset-carrying
/// times the mobile app receives.
/// Mindbody sends some times (classes, booking windows) as site-local clock values without an offset;
/// the SDK reads those as UTC, so their clock value is reinterpreted as site-local here.
/// Request times are instants: a site-local midnight is sent as the UTC instant it is.
/// </summary>
public class SiteClock
{
    private readonly MindbodyGateway _gateway;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _nextRefresh;
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromHours(6);

    public SiteClock(MindbodyGateway gateway, TimeProvider time)
    {
        _gateway = gateway;
        _time = time;
    }

    public DateTimeOffset UtcNow => _time.GetUtcNow();

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        var zone = _zone;
        if (zone != null && _time.GetUtcNow() < _nextRefresh) return zone;

        await _gate.WaitAsync(ct);
        try
        {
            if (_zone != null && _time.GetUtcNow() < _nextRefresh) return _zone;
            try
            {
                var id = await _gateway.GetSiteTimeZoneIdAsync(ct);
                _zone = Resolve(id);
                _nextRefresh = _time.GetUtcNow() + RefreshEvery;
            }
            catch (StudioException) when (_zone != null)
            {
                // keep serving the last known zone; try again shortly
                _nextRefresh = _time.GetUtcNow() + TimeSpan.FromMinutes(5);
            }
            return _zone!;
        }
        finally
        {
            _gate.Release();
        }
    }

    public static TimeZoneInfo Resolve(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new StudioException(502, "The studio's time zone is not available.");
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var win))
            {
                try { return TimeZoneInfo.FindSystemTimeZoneById(win); } catch (Exception) { }
            }
            if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana))
            {
                try { return TimeZoneInfo.FindSystemTimeZoneById(iana); } catch (Exception) { }
            }
            throw new StudioException(502, "The studio's time zone is not recognised.", ex);
        }
    }

    /// <summary>Today's calendar date at the studio.</summary>
    public async Task<DateOnly> TodayAsync(CancellationToken ct)
    {
        var zone = await GetZoneAsync(ct);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_time.GetUtcNow(), zone).DateTime);
    }

    /// <summary>Site-local midnight of the date, as an instant (a request time).</summary>
    public static DateTimeOffset StartOfDay(TimeZoneInfo zone, DateOnly date)
        => ClockToInstant(zone, date.ToDateTime(TimeOnly.MinValue));

    /// <summary>
    /// A site-local clock time as an instant. A clock time that does not exist (DST gap) moves forward
    /// by the gap; an ambiguous one takes its first (earlier) occurrence.
    /// </summary>
    public static DateTimeOffset ClockToInstant(TimeZoneInfo zone, DateTime clock)
    {
        clock = DateTime.SpecifyKind(clock, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(clock))
        {
            var before = zone.GetUtcOffset(clock.AddHours(-3));
            return new DateTimeOffset(clock, before).ToUniversalTime();
        }
        if (zone.IsAmbiguousTime(clock))
        {
            var offsets = zone.GetAmbiguousTimeOffsets(clock);
            var first = offsets[0] > offsets[1] ? offsets[0] : offsets[1]; // larger offset = earlier instant
            return new DateTimeOffset(clock, first);
        }
        return new DateTimeOffset(clock, zone.GetUtcOffset(clock));
    }

    /// <summary>True when the clock time exists in the zone.</summary>
    public static bool Exists(TimeZoneInfo zone, DateTime clock)
        => !zone.IsInvalidTime(DateTime.SpecifyKind(clock, DateTimeKind.Unspecified));

    /// <summary>A time Mindbody sent as a site-local clock value (which the SDK read as UTC).</summary>
    public static DateTimeOffset? FromSiteLocalClock(TimeZoneInfo zone, DateTimeOffset? value)
        => value is null ? null : ClockToInstant(zone, value.Value.DateTime);

    /// <summary>ISO-8601 date-time with the site's UTC offset at that instant, e.g. 2026-12-07T07:00:00-08:00.</summary>
    public static string Format(TimeZoneInfo zone, DateTimeOffset instant)
        => TimeZoneInfo.ConvertTime(instant, zone).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    public static DateOnly SiteDate(TimeZoneInfo zone, DateTimeOffset instant)
        => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).DateTime);
}
