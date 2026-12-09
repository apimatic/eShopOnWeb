using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio site's time zone and every conversion between instants and the site's wall clock.
/// Mindbody reports class and session times as site wall-clock times without an offset; the SDK stamps
/// the offset of the machine it runs on onto those, so such values are re-read as wall-clock time.
/// </summary>
public class SiteClock
{
    private static readonly TimeSpan Ttl = TimeSpan.FromHours(6);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly StaffTokenProvider _tokens;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _loaded;

    public SiteClock(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings, StaffTokenProvider tokens)
    {
        _client = client;
        _settings = settings.Value;
        _tokens = tokens;
    }

    public async Task<TimeZoneInfo> ZoneAsync(CancellationToken ct)
    {
        if (_zone is not null && DateTimeOffset.UtcNow - _loaded < Ttl)
            return _zone;

        await _gate.WaitAsync(ct);
        try
        {
            if (_zone is not null && DateTimeOffset.UtcNow - _loaded < Ttl)
                return _zone;

            var token = await _tokens.GetAsync(ct);
            var response = await _client.SiteApi.GetSites(new GetSitesOperationRequest
            {
                Authorization = token,
                RequestSiteIds = [int.Parse(_settings.SiteId!)]
            }, new MindbodyPublicApi.Core.RequestOptions
            {
                // The request record of GetSites has no SiteId member; the site travels as a header.
                Headers = [new HeaderParam("SiteId", _settings.SiteId)]
            }, ct);

            var id = response.Sites?.Count > 0 ? response.Sites[0].TimeZone : null;
            _zone = Resolve(id) ?? throw new InvalidOperationException("The studio site's time zone is unknown.");
            _loaded = DateTimeOffset.UtcNow;
            return _zone;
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
        if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var windows) && windows is not null)
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(windows); }
            catch (TimeZoneNotFoundException) { }
        }
        return null;
    }

    /// <summary>A site wall-clock time as an instant with the site's offset at that moment.</summary>
    public static DateTimeOffset FromWallClock(TimeZoneInfo zone, DateTime wall)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall))
            wall = wall.AddHours(1); // inside the spring-forward gap: the clock jumps over it
        var offset = zone.IsAmbiguousTime(wall)
            ? zone.GetAmbiguousTimeOffsets(wall).Max()   // first occurrence
            : zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    /// <summary>A value Mindbody sent without an offset (the SDK stamped the local machine offset on it).</summary>
    public static DateTimeOffset FromOffsetless(TimeZoneInfo zone, DateTimeOffset value)
        => FromWallClock(zone, value.DateTime);

    /// <summary>A value Mindbody sent with an explicit offset: the same instant, shown with the site's offset.</summary>
    public static DateTimeOffset ToSite(TimeZoneInfo zone, DateTimeOffset value)
        => TimeZoneInfo.ConvertTime(value, zone);

    /// <summary>The instant a site day starts, as sent in date filters.</summary>
    public static DateTimeOffset StartOfDay(TimeZoneInfo zone, DateOnly day)
        => FromWallClock(zone, day.ToDateTime(TimeOnly.MinValue));

    public static DateOnly Today(TimeZoneInfo zone)
        => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);
}
