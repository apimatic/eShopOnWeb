using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio's own time zone (from the site, refreshed on a TTL) and the single place every
/// date-time is converted. Mindbody class and availability times are wall-clock times of the site;
/// the app always hands out times with their UTC offset.
/// </summary>
public class StudioClock
{
    private static readonly TimeSpan Ttl = TimeSpan.FromHours(6);

    private readonly MindbodyPublicApiClient _client;
    private readonly StudioTokenProvider _tokens;
    private readonly MindbodySettings _settings;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _loaded;

    public StudioClock(MindbodyPublicApiClient client, StudioTokenProvider tokens, IOptions<MindbodySettings> settings,
        TimeProvider time)
    {
        _client = client;
        _tokens = tokens;
        _settings = settings.Value;
        _time = time;
    }

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        if (_zone is not null && _time.GetUtcNow() - _loaded < Ttl) return _zone;

        await _gate.WaitAsync(ct);
        try
        {
            if (_zone is not null && _time.GetUtcNow() - _loaded < Ttl) return _zone;
            try
            {
                var token = await _tokens.GetAsync(ct);
                var response = await _client.SiteApi.GetSites(new GetSitesOperationRequest
                {
                    Authorization = token,
                    RequestSiteIds = [int.Parse(_settings.SiteId!, CultureInfo.InvariantCulture)]
                },
                // GetSites' request record has no SiteId member; the provider still wants the header.
                new RequestOptions { Headers = [new HeaderParam("SiteId", _settings.SiteId!)] }, ct);

                var id = response.Sites is { Count: > 0 } ? response.Sites[0].TimeZone : null;
                if (string.IsNullOrWhiteSpace(id))
                    throw new StudioException(503, "The studio time zone is not available.");
                _zone = TimeZoneInfo.FindSystemTimeZoneById(id);
                _loaded = _time.GetUtcNow();
            }
            catch (Exception ex) when (_zone is not null && ex is not OperationCanceledException)
            {
                // keep serving the last known zone; try again after a short pause rather than on every call
                _loaded = _time.GetUtcNow() - Ttl + TimeSpan.FromMinutes(5);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                throw new StudioException(503, "The studio time zone could not be resolved.", ex);
            }
            return _zone!;
        }
        finally
        {
            _gate.Release();
        }
    }

    public DateTimeOffset Now(TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(_time.GetUtcNow(), zone);

    /// <summary>A studio wall-clock time as the SDK parsed it (the wall clock is in <c>.DateTime</c>), as an instant.</summary>
    public static DateTimeOffset FromWall(DateTimeOffset providerValue, TimeZoneInfo zone) => FromWall(providerValue.DateTime, zone);

    public static DateTimeOffset FromWall(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1); // spring-forward gap
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall));
    }

    /// <summary>ISO-8601 date-time with its UTC offset.</summary>
    public static string Iso(DateTimeOffset value) => value.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
}
