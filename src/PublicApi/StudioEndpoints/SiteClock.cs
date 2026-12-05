using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The studio's time zone (read from the site, cached with a TTL so a change is picked up) and the rules for
/// turning what the SDK hands back into ISO-8601 date-times with the site's UTC offset.
/// </summary>
public sealed class SiteClock
{
    private static readonly TimeSpan Ttl = TimeSpan.FromHours(6);

    private readonly MindbodyGateway _gateway;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _loaded;

    public SiteClock(MindbodyGateway gateway)
    {
        _gateway = gateway;
    }

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        var zone = _zone;
        if (zone is not null && DateTimeOffset.UtcNow - _loaded < Ttl)
        {
            return zone;
        }

        await _gate.WaitAsync(ct);
        try
        {
            if (_zone is not null && DateTimeOffset.UtcNow - _loaded < Ttl)
            {
                return _zone;
            }

            var response = await _gateway.ReadPublicAsync(() => _gateway.Client.SiteApi.GetSites(new GetSitesOperationRequest
            {
                // The studio answers GetSites to the API key alone; an empty header value is not a valid header,
                // so the member is left null and the header is omitted.
                Authorization = null!,
                RequestSiteIds = [int.Parse(_gateway.SiteId, CultureInfo.InvariantCulture)],
            }, cancellationToken: ct), ct);

            var name = response.Sites?.Count > 0 ? response.Sites[0].TimeZone : null;
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new StudioException(502, "The studio did not report its time zone.", "studio_bad_response");
            }

            try
            {
                _zone = TimeZoneInfo.FindSystemTimeZoneById(name);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                throw new StudioException(502, $"The studio's time zone '{name}' is not known to this server.", "studio_bad_response", ex);
            }

            _loaded = DateTimeOffset.UtcNow;
            return _zone;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>"Now" on the studio's wall clock.</summary>
    public async Task<DateTimeOffset> NowAsync(CancellationToken ct)
    {
        var zone = await GetZoneAsync(ct);
        return TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone);
    }

    /// <summary>The offset the studio observes at a given wall-clock time.</summary>
    public static DateTimeOffset FromWallClock(DateTime wall, TimeZoneInfo zone)
    {
        var unspecified = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(unspecified))
        {
            unspecified = unspecified.AddHours(1);
        }

        var offset = zone.IsAmbiguousTime(unspecified) ? zone.GetAmbiguousTimeOffsets(unspecified)[^1] : zone.GetUtcOffset(unspecified);
        return new DateTimeOffset(unspecified, offset);
    }

    /// <summary>
    /// A time the provider sends without an offset is the studio's wall clock (the SDK stamps it +00:00):
    /// keep the wall clock and attach the studio's offset for that moment.
    /// </summary>
    public static DateTimeOffset FromProviderLocal(DateTimeOffset value, TimeZoneInfo zone) => FromWallClock(value.DateTime, zone);

    /// <summary>
    /// The calendar day sent as a date filter. The SDK writes dates in UTC, and some operations read them on the studio's
    /// clock, so midnight UTC would land on the previous day for a studio west of Greenwich: send noon UTC, which is the
    /// same calendar day on both readings for any studio within 11 hours of UTC.
    /// </summary>
    public static DateTimeOffset DateFilter(DateTime day) => new(DateTime.SpecifyKind(day.Date.AddHours(12), DateTimeKind.Unspecified), TimeSpan.Zero);

    /// <summary>A wall-clock moment written as the SDK writes it (the SDK sends the offset-zero reading).</summary>
    public static DateTimeOffset WallAsWritten(DateTime wall) => new(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero);

    public static string Iso(DateTimeOffset value) => value.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
}
