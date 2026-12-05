using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio's time zone. Mindbody sends class and availability times as local wall-clock values with no
/// offset, so every time the app returns is anchored here: wall clock + the zone's offset on that date.
/// </summary>
public sealed class SiteClock
{
    private static readonly TimeSpan Refresh = TimeSpan.FromHours(12);
    private readonly MindbodyGateway _gateway;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _loaded;

    public SiteClock(MindbodyGateway gateway, TimeProvider time)
    {
        _gateway = gateway;
        _time = time;
    }

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        if (_zone is not null && _time.GetUtcNow() - _loaded < Refresh) return _zone;

        await _gate.WaitAsync(ct);
        try
        {
            if (_zone is not null && _time.GetUtcNow() - _loaded < Refresh) return _zone;
            try
            {
                var response = await _gateway.ReadAsync(token => _gateway.Client.SiteApi.GetSites(
                    new GetSitesOperationRequest { Authorization = token },
                    // GetSites has no SiteId member, but the staff token is bound to our site and the studio checks the header.
                    new MindbodyPublicApi.Core.RequestOptions { Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("SiteId", _gateway.SiteId)] },
                    cancellationToken: ct), ct);
                var id = response.Sites?.FirstOrDefault()?.TimeZone;
                if (string.IsNullOrWhiteSpace(id))
                    throw new StudioException(424, "The studio did not report its time zone.");
                _zone = TimeZoneInfo.FindSystemTimeZoneById(id);
                _loaded = _time.GetUtcNow();
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                if (_zone is null) throw new StudioException(424, "The studio's time zone is not known to this server.", ex);
            }
            catch (StudioException) when (_zone is not null)
            {
                // keep serving the zone we already know; zones do not change
            }
            return _zone!;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Today's date at the studio.</summary>
    public async Task<DateOnly> TodayAsync(CancellationToken ct)
    {
        var zone = await GetZoneAsync(ct);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_time.GetUtcNow(), zone).DateTime);
    }

    /// <summary>A studio wall-clock time (as Mindbody sends it) with the studio's UTC offset on that date.</summary>
    public static DateTimeOffset Anchor(TimeZoneInfo zone, DateTime wall)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    /// <summary>The wall-clock part of a value read from Mindbody, which has no real offset.</summary>
    public static DateTimeOffset FromProvider(TimeZoneInfo zone, DateTimeOffset value) => Anchor(zone, value.DateTime);

    /// <summary>
    /// A date sent to Mindbody. The studio converts what it receives into its own zone and compares dates, so the
    /// date is sent as midnight at the studio's own offset (the zone must already have been loaded).
    /// </summary>
    public DateTimeOffset ForRequest(DateOnly date) =>
        Anchor(_zone ?? throw new InvalidOperationException("The studio time zone is not loaded."),
            date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified));

    /// <summary>
    /// A time sent in a request body. The studio reads the clock part of a body value as studio-local time and
    /// ignores the real offset, so the wall clock is sent as-is with a zero offset.
    /// </summary>
    public static DateTimeOffset ForBody(DateTimeOffset anchored) => new(anchored.DateTime, TimeSpan.Zero);
}
