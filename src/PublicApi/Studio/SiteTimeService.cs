using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi;
using MindbodyPublicApi.Requests.SiteApi;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio's time zone, and the conversions between Mindbody's wall-clock values and instants with an offset.
/// The SDK labels every value it parses as UTC; for the fields this app reads (class times, availabilities, session
/// time grid) the digits are the studio's local wall-clock, so the real offset (DST-correct) is applied here.
/// </summary>
public class SiteTimeService
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromHours(6);

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodyGateway _gateway;
    private readonly IOptionsMonitor<MindbodySettings> _settings;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _loadedAt;

    public SiteTimeService(MindbodyPublicApiClient client, MindbodyGateway gateway,
        IOptionsMonitor<MindbodySettings> settings, TimeProvider clock)
    {
        _client = client;
        _gateway = gateway;
        _settings = settings;
        _clock = clock;
    }

    public DateTimeOffset UtcNow => _clock.GetUtcNow();

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        if (_zone is not null && _clock.GetUtcNow() - _loadedAt < CacheFor)
            return _zone;

        await _gate.WaitAsync(ct);
        try
        {
            if (_zone is not null && _clock.GetUtcNow() - _loadedAt < CacheFor)
                return _zone;

            var siteId = _settings.CurrentValue.SiteId!;
            if (!int.TryParse(siteId, out var siteNumber))
                throw StudioFailure.Unavailable("The studio is not configured correctly.");

            var response = await _gateway.CallAsync((token, c) => _client.SiteApi.GetSites(new GetSitesOperationRequest
            {
                Authorization = token,
                RequestSiteIds = new[] { siteNumber },
            }, cancellationToken: c), ct);

            var id = response.Sites?.FirstOrDefault(s => s.Id == siteNumber)?.TimeZone
                     ?? response.Sites?.FirstOrDefault()?.TimeZone;
            _zone = Resolve(id);
            _loadedAt = _clock.GetUtcNow();
            return _zone;
        }
        catch (ProviderRefusedException ex)
        {
            throw StudioFailure.Unavailable("The studio is temporarily unavailable, try again later.", ex);
        }
        catch (ProviderUnknownException ex)
        {
            throw StudioFailure.Unavailable("The studio is temporarily unavailable, try again later.", ex);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static TimeZoneInfo Resolve(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw StudioFailure.Unavailable("The studio's time zone is unknown.");
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException || ex is InvalidTimeZoneException)
        {
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var windowsId))
                return TimeZoneInfo.FindSystemTimeZoneById(windowsId);
            throw StudioFailure.Unavailable("The studio's time zone is unknown.");
        }
    }

    /// <summary>A wall-clock value (digits as parsed by the SDK) as an instant with the studio's offset at that time.</summary>
    public static DateTimeOffset FromSiteLocal(DateTimeOffset sdkValue, TimeZoneInfo zone)
        => FromWallClock(DateTime.SpecifyKind(sdkValue.DateTime, DateTimeKind.Unspecified), zone);

    public static DateTimeOffset FromWallClock(DateTime wall, TimeZoneInfo zone)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall))
            wall = wall.AddHours(1); // spring-forward gap: the first valid wall-clock time after it
        var offset = zone.IsAmbiguousTime(wall)
            ? zone.GetAmbiguousTimeOffsets(wall).Max() // fall-back overlap: the earlier occurrence
            : zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    /// <summary>The calendar day it currently is at the studio.</summary>
    public DateOnly Today(TimeZoneInfo zone)
        => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_clock.GetUtcNow(), zone).DateTime);

    /// <summary>Midnight UTC of a calendar date: the SDK writes request dates in UTC, so the date part survives.</summary>
    public static DateTimeOffset RequestDate(DateOnly date)
        => new(date.Year, date.Month, date.Day, 0, 0, 0, TimeSpan.Zero);
}
