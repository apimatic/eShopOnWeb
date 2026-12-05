using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio's time zone, read from Mindbody (<c>GetSites</c>). Mindbody sends class and availability times as
/// wall-clock times of the site with no offset; every time the app returns is rendered as an ISO-8601
/// date-time with the site zone's UTC offset for that instant.
/// </summary>
public sealed class SiteClock
{
    private static readonly TimeSpan Ttl = TimeSpan.FromHours(1);
    private readonly MindbodyGateway _gateway;
    private readonly TimeProvider _clock;
    private readonly ILogger<SiteClock> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _fetched;

    public SiteClock(MindbodyGateway gateway, ILogger<SiteClock> logger, TimeProvider? clock = null)
    {
        _gateway = gateway;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        if (_zone is not null && _clock.GetUtcNow() - _fetched < Ttl) return _zone;
        await _gate.WaitAsync(ct);
        try
        {
            if (_zone is not null && _clock.GetUtcNow() - _fetched < Ttl) return _zone;
            try
            {
                var siteId = int.Parse(_gateway.SiteId, CultureInfo.InvariantCulture);
                var response = await _gateway.CallAsync(token => _gateway.Client.SiteApi.GetSites(
                    new GetSitesOperationRequest { Authorization = token, RequestSiteIds = new[] { siteId } },
                    // this request record has no SiteId member, so the site header the user token is checked against goes here
                    new MindbodyPublicApi.Core.RequestOptions { Headers = new[] { new MindbodyPublicApi.Core.Models.HeaderParam("SiteId", _gateway.SiteId) } },
                    cancellationToken: ct), ct);
                var id = response.Sites?.FirstOrDefault(s => s.Id == siteId)?.TimeZone ?? response.Sites?.FirstOrDefault()?.TimeZone;
                if (string.IsNullOrWhiteSpace(id)) throw new StudioException(502, "The studio's time zone is unknown.");
                _zone = TimeZoneInfo.FindSystemTimeZoneById(id);
                _fetched = _clock.GetUtcNow();
            }
            catch (Exception ex) when (_zone is not null && ex is MindbodyUnknownException or MindbodyRefusal)
            {
                _logger.LogWarning(ex, "Could not refresh the studio time zone; keeping the last known one");
            }
            catch (TimeZoneNotFoundException ex)
            {
                throw new StudioException(502, "The studio's time zone is not available on this host.", ex);
            }
            catch (MindbodyUnknownException ex)
            {
                throw new StudioException(504, "The studio system did not answer in time.", ex);
            }
            catch (MindbodyRefusal ex)
            {
                throw ex.ToStudioException();
            }
            return _zone!;
        }
        finally { _gate.Release(); }
    }

    public async Task<DateTime> NowLocalAsync(CancellationToken ct)
        => TimeZoneInfo.ConvertTime(_clock.GetUtcNow(), await GetZoneAsync(ct)).DateTime;

    public async Task<DateOnly> TodayAsync(CancellationToken ct) => DateOnly.FromDateTime(await NowLocalAsync(ct));

    /// <summary>Wall-clock site time (as Mindbody sends it) to ISO-8601 with the site's UTC offset.</summary>
    public async Task<string> IsoAsync(DateTime wall, CancellationToken ct)
        => Iso(wall, await GetZoneAsync(ct));

    public static string Iso(DateTime wall, TimeZoneInfo zone)
    {
        var unspecified = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        var offset = zone.IsInvalidTime(unspecified) ? zone.BaseUtcOffset : zone.GetUtcOffset(unspecified);
        return new DateTimeOffset(unspecified, offset).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
    }

    /// <summary>The wall-clock time as sent by Mindbody (it carries no zone, so the parsed offset is meaningless).</summary>
    public static DateTime Wall(DateTimeOffset mindbodyValue) => mindbodyValue.DateTime;

    /// <summary>A caller's instant converted to the site's wall-clock time.</summary>
    public async Task<DateTime> ToSiteWallAsync(DateTimeOffset instant, CancellationToken ct)
        => TimeZoneInfo.ConvertTime(instant, await GetZoneAsync(ct)).DateTime;

    /// <summary>Wall-clock site time as the SDK's DateTimeOffset (Mindbody reads the local part).</summary>
    public static DateTimeOffset ForMindbody(DateTime wall, TimeZoneInfo zone)
    {
        var unspecified = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        var offset = zone.IsInvalidTime(unspecified) ? zone.BaseUtcOffset : zone.GetUtcOffset(unspecified);
        return new DateTimeOffset(unspecified, offset);
    }
}
