using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The studio site's time zone. The studio sends wall-clock times of the site without an offset,
/// and the SDK stamps them with the offset of whatever machine runs this app, so the offset it
/// hands back is never trusted: the wall clock is kept and the site's own offset for that
/// instant is computed here.
/// </summary>
public class SiteClock
{
    public const string IsoFormat = "yyyy-MM-dd'T'HH:mm:sszzz";
    private static readonly TimeSpan CacheFor = TimeSpan.FromHours(6);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _fetched;

    public SiteClock(MindbodyPublicApiClient client, IOptions<MindbodySettings> settings, TimeProvider time)
    {
        _client = client;
        _settings = settings.Value;
        _time = time;
    }

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        var cached = _zone;
        if (cached is not null && _time.GetUtcNow() - _fetched < CacheFor)
            return cached;

        await _gate.WaitAsync(ct);
        try
        {
            if (_zone is not null && _time.GetUtcNow() - _fetched < CacheFor)
                return _zone;

            if (!int.TryParse(_settings.SiteId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var siteId))
                throw new StudioException(503, "The studio site id is not numeric.");

            // GetSites has no SiteId member and refuses a token that comes without one: ask for
            // the one site, add the siteId header, and send no authorization (the request record
            // would otherwise send an empty header, which the HTTP stack refuses).
            var options = new MindbodyPublicApi.Core.RequestOptions
            {
                Headers =
                [
                    new HeaderParam("authorization", (string?)null),
                    new HeaderParam("siteId", _settings.SiteId),
                ],
            };

            string? zoneId;
            try
            {
                var response = await _client.SiteApi.GetSites(
                    new GetSitesOperationRequest { RequestSiteIds = [siteId] }, options, ct);
                zoneId = response.Sites?.FirstOrDefault(s => s.Id == siteId)?.TimeZone;
            }
            catch (SdkException ex)
            {
                throw new StudioException(503, "The studio's time zone could not be read.", inner: ex);
            }

            if (string.IsNullOrWhiteSpace(zoneId))
                throw new StudioException(503, "The studio did not say which time zone it is in.");
            try
            {
                _zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                throw new StudioException(503, $"The studio's time zone '{zoneId}' is not known to this server.", inner: ex);
            }
            _fetched = _time.GetUtcNow();
            return _zone;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The site wall-clock "now".</summary>
    public async Task<DateTime> NowAsync(CancellationToken ct)
    {
        var zone = await GetZoneAsync(ct);
        return TimeZoneInfo.ConvertTime(_time.GetUtcNow(), zone).DateTime;
    }

    /// <summary>A site wall-clock time as a date-time carrying the site's real UTC offset.</summary>
    public static DateTimeOffset At(TimeZoneInfo zone, DateTime wall)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall))
            wall = wall.AddHours(1);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    /// <summary>
    /// A site wall-clock time as the studio wants it in a request: the studio reads the UTC clock of a
    /// date-time we send as the site's wall clock, so the wall clock goes out stamped +00:00. (A site offset
    /// here would move the time, and for a date-only filter the day.)
    /// </summary>
    public static DateTimeOffset Wire(DateTime wall) => new(DateTime.SpecifyKind(wall, DateTimeKind.Unspecified), TimeSpan.Zero);

    /// <summary>Re-reads a value the SDK parsed: keeps its wall clock, ignores its offset.</summary>
    public static DateTimeOffset FromSdk(TimeZoneInfo zone, DateTimeOffset sdkValue) => At(zone, sdkValue.DateTime);

    public static string Format(DateTimeOffset value) => value.ToString(IsoFormat, CultureInfo.InvariantCulture);
}
