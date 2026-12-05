using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Hooks;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Mindbody reports class and session times as the studio's local wall-clock time without any offset (the SDK
/// reads such a value as UTC), so every time that comes back is re-read here in the studio's own time zone and
/// every time that goes out is written with the studio's offset for that instant.
/// </summary>
public class SiteClock
{
    private static readonly TimeSpan ZoneLifetime = TimeSpan.FromHours(12);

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

    public DateTimeOffset UtcNow => _time.GetUtcNow();

    public async Task<TimeZoneInfo> ZoneAsync(CancellationToken ct)
    {
        if (_zone is not null && _time.GetUtcNow() - _loaded < ZoneLifetime)
            return _zone;

        await _gate.WaitAsync(ct);
        try
        {
            if (_zone is not null && _time.GetUtcNow() - _loaded < ZoneLifetime)
                return _zone;

            try
            {
                var siteId = _gateway.SiteId;
                var response = await _gateway.CallAsync((auth, token) => _gateway.Client.SiteApi.GetSites(
                    new GetSitesOperationRequest { Authorization = auth },
                    // GetSites has no site member on its request record; the site is named by header.
                    new RequestOptions { Hooks = [SdkHook.OnRequest((request, _) => request.Headers.TryAddWithoutValidation("SiteId", siteId))] },
                    token), false, ct);

                var id = response.Sites is { Count: > 0 } sites ? sites[0].TimeZone : null;
                if (string.IsNullOrWhiteSpace(id))
                    throw new StudioProviderException(null, null, null, false);

                _zone = TimeZoneInfo.FindSystemTimeZoneById(id);
                _loaded = _time.GetUtcNow();
            }
            catch (Exception ex) when (_zone is not null && ex is StudioException or TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                // Keep serving the last known zone rather than fail every request on a refresh hiccup.
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                throw new StudioProviderException(null, null, null, false, ex);
            }

            return _zone!;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The instant of a studio-local time that Mindbody sent (its offset, if any, is meaningless).</summary>
    public static DateTimeOffset FromLocal(DateTimeOffset parsed, TimeZoneInfo zone) => FromLocal(parsed.DateTime, zone);

    public static DateTimeOffset FromLocal(DateTime local, TimeZoneInfo zone)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local))
            local = local.AddHours(1); // spring-forward gap: the first valid wall-clock time after it
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    public static DateTimeOffset InZone(DateTimeOffset instant, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(instant, zone);

    /// <summary>ISO-8601 date-time with the studio's UTC offset for that instant.</summary>
    public static string Format(DateTimeOffset instant, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(instant, zone).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    public async Task<DateOnly> TodayAsync(CancellationToken ct)
    {
        var zone = await ZoneAsync(ct);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_time.GetUtcNow(), zone).DateTime);
    }

    /// <summary>
    /// A calendar day as the instant Mindbody reads it as: the SDK sends every date-time in UTC and the studio converts it
    /// back to its own time zone to find the day, so local noon names the right day whichever way the date is read.
    /// </summary>
    public static DateTimeOffset DateParam(DateOnly date, TimeZoneInfo zone) => FromLocal(date.ToDateTime(new TimeOnly(12, 0)), zone);

    /// <summary>
    /// A time in a request BODY (an appointment's start and end, a birth date): the studio reads the digits as its own
    /// wall-clock time and does not convert them, so those digits are sent with the SDK's UTC label.
    /// </summary>
    public static DateTimeOffset BodyParam(DateTime studioLocal) => new(DateTime.SpecifyKind(studioLocal, DateTimeKind.Unspecified), TimeSpan.Zero);

    /// <summary>The instant a studio-local calendar day starts.</summary>
    public static DateTimeOffset StartOfDay(DateOnly date, TimeZoneInfo zone) => FromLocal(date.ToDateTime(TimeOnly.MinValue), zone);
}
