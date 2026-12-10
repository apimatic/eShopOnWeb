using System;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio's own clock. Mindbody sends class, availability and appointment times as site-local wall-clock
/// values without an offset (the SDK reads those as UTC, so only the wall-clock part is meaningful). This turns
/// them into real instants / ISO-8601 values with the site's offset on that very date, so a daylight-saving
/// change during weeks of uptime is handled per date. The zone is re-read from the site regularly.
/// </summary>
public sealed class SiteClock
{
    private static readonly TimeSpan Refresh = TimeSpan.FromHours(1);

    private readonly MindbodyGateway _gateway;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _fetched;

    public SiteClock(MindbodyGateway gateway, TimeProvider clock)
    {
        _gateway = gateway;
        _clock = clock;
    }

    public DateTimeOffset UtcNow => _clock.GetUtcNow();

    public async Task<TimeZoneInfo> ZoneAsync(CancellationToken ct)
    {
        var z = _zone;
        if (z != null && _clock.GetUtcNow() - _fetched < Refresh) return z;
        await _gate.WaitAsync(ct);
        try
        {
            if (_zone != null && _clock.GetUtcNow() - _fetched < Refresh) return _zone;
            try
            {
                var sites = await _gateway.Call((auth, c) => _gateway.Client.SiteApi.GetSites(
                    new GetSitesOperationRequest
                    {
                        Authorization = auth,
                        RequestSiteIds = [int.Parse(_gateway.SiteId, System.Globalization.CultureInfo.InvariantCulture)]
                    },
                    // GetSites has no SiteId member on its request record, yet the studio rejects the call without the header.
                    new MindbodyPublicApi.Core.RequestOptions
                    {
                        Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("siteId", _gateway.SiteId)]
                    }, c), ct);
                var id = sites.Sites?.Count > 0 ? sites.Sites[0].TimeZone : null;
                _zone = Resolve(id);
                _fetched = _clock.GetUtcNow();
            }
            catch (StudioException) when (_zone != null)
            {
                // keep the last known zone through a transient failure
                _fetched = _clock.GetUtcNow() - Refresh + TimeSpan.FromMinutes(1);
            }
            return _zone ?? throw new StudioException(503, "The studio's time zone is not available.");
        }
        finally
        {
            _gate.Release();
        }
    }

    private static TimeZoneInfo Resolve(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new StudioException(503, "The studio's time zone is not available.");
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var win))
                return TimeZoneInfo.FindSystemTimeZoneById(win);
            throw new StudioException(503, "The studio's time zone is not available.", ex);
        }
    }

    public async Task<DateOnly> TodayAsync(CancellationToken ct)
    {
        var zone = await ZoneAsync(ct);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_clock.GetUtcNow(), zone).DateTime);
    }

    /// <summary>The wall clock Mindbody meant: the SDK's value with its (meaningless) offset dropped.</summary>
    public static DateTime Wall(DateTimeOffset sdkValue) => DateTime.SpecifyKind(sdkValue.DateTime, DateTimeKind.Unspecified);

    /// <summary>A site-local wall-clock time as a real instant with the site's offset on that date.</summary>
    public static DateTimeOffset At(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1); // skipped by the spring-forward gap
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    public static DateTimeOffset At(DateTimeOffset sdkValue, TimeZoneInfo zone) => At(Wall(sdkValue), zone);

    /// <summary>ISO-8601 date-time with its UTC offset.</summary>
    public static string Iso(DateTimeOffset instant) =>
        instant.ToString("yyyy-MM-dd'T'HH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture);

    public static DateTime EndOfDay(DateOnly day) => day.ToDateTime(new TimeOnly(23, 59, 59));

    /// <summary>How a site-local date/time is sent to Mindbody: the wall clock, offset not significant.</summary>
    public static DateTimeOffset ForMindbody(DateTime wall) =>
        new(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero);
}
