using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Knows the studio's time zone. Mindbody sends class and availability times as the studio's local wall
/// clock with no offset (the SDK labels them UTC); everything the app returns carries a real UTC offset.
/// </summary>
public class SiteClock
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(12);

    private readonly StudioGateway _gateway;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _loaded;

    public SiteClock(StudioGateway gateway)
    {
        _gateway = gateway;
    }

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        if (_zone is not null && DateTimeOffset.UtcNow - _loaded < MaxAge)
        {
            return _zone;
        }

        await _lock.WaitAsync(ct);
        try
        {
            if (_zone is not null && DateTimeOffset.UtcNow - _loaded < MaxAge)
            {
                return _zone;
            }

            try
            {
                var response = await _gateway.Staff((c, token, t) => c.SiteApi.GetSites(
                    new MindbodyPublicApi.Requests.SiteApi.GetSitesOperationRequest
                    {
                        Authorization = token,
                        RequestSiteIds = int.TryParse(_gateway.SiteId, out var id) ? new[] { id } : null,
                    },
                    // GetSites has no SiteId member, but a staff token is bound to one site and the call is
                    // refused unless the SiteId header names it
                    new MindbodyPublicApi.Core.RequestOptions
                    {
                        Hooks = new[] { MindbodyPublicApi.Core.Hooks.SdkHook.OnRequest((req, _) => req.Headers.TryAddWithoutValidation("SiteId", _gateway.SiteId)) },
                    },
                    t), ct);
                var name = response.Sites?.FirstOrDefault()?.TimeZone;
                if (string.IsNullOrWhiteSpace(name))
                {
                    throw new StudioException(502, "The studio's time zone is unknown.");
                }

                _zone = TimeZoneInfo.FindSystemTimeZoneById(name);
                _loaded = DateTimeOffset.UtcNow;
                return _zone;
            }
            catch (TimeZoneNotFoundException ex)
            {
                if (_zone is not null)
                {
                    return _zone;
                }

                throw new StudioException(502, "The studio's time zone is not supported.", inner: ex);
            }
            catch (StudioException) when (_zone is not null)
            {
                // keep serving the last known zone rather than failing every request
                return _zone;
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Today's date at the studio.</summary>
    public async Task<DateOnly> TodayAsync(CancellationToken ct)
    {
        var zone = await GetZoneAsync(ct);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);
    }

    /// <summary>
    /// Reads a time Mindbody sent as studio-local wall clock (which the SDK parsed as if it were UTC)
    /// and returns the true instant with the studio's offset.
    /// </summary>
    public static DateTimeOffset FromSiteWall(DateTimeOffset sdkValue, TimeZoneInfo zone)
        => FromWall(DateTime.SpecifyKind(sdkValue.UtcDateTime, DateTimeKind.Unspecified), zone);

    public static DateTimeOffset FromWall(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall))
        {
            wall = wall.AddHours(1);
        }

        var offset = zone.IsAmbiguousTime(wall)
            ? zone.GetAmbiguousTimeOffsets(wall).Max()
            : zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    /// <summary>The value the SDK must be given so that the studio-local wall clock reaches Mindbody.</summary>
    public static DateTimeOffset ToSdkWall(DateTime wall)
        => new(DateTime.SpecifyKind(wall, DateTimeKind.Utc), TimeSpan.Zero);

    public static DateTimeOffset ToSdkDate(DateOnly date)
        => ToSdkWall(date.ToDateTime(TimeOnly.MinValue));
}
