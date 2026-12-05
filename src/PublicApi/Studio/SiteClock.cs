using System;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio's own clock. Mindbody sends local clock values without an offset, which the SDK reads as UTC;
/// <see cref="FromSdk"/> re-reads them as site-local time so every time handed to the app carries its true offset.
/// </summary>
public class SiteClock
{
    private static readonly TimeSpan Ttl = TimeSpan.FromHours(24);

    private readonly StudioGateway _gateway;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _loaded;

    public SiteClock(StudioGateway gateway) => _gateway = gateway;

    public async Task<TimeZoneInfo> ZoneAsync(CancellationToken ct)
    {
        if (_zone is not null && DateTimeOffset.UtcNow - _loaded < Ttl) return _zone;
        await _gate.WaitAsync(ct);
        try
        {
            if (_zone is not null && DateTimeOffset.UtcNow - _loaded < Ttl) return _zone;
            var response = await _gateway.Staff((token, t) => _gateway.Client.SiteApi.GetSites(new GetSitesOperationRequest
            {
                Authorization = token,
                RequestSiteIds = new[] { _gateway.SiteIdNumber },
            }, new RequestOptions { Headers = new[] { new HeaderParam("SiteId", _gateway.SiteId) } }, t), ct);

            var id = response.Sites?.Count > 0 ? response.Sites[0].TimeZone : null;
            TimeZoneInfo? zone = null;
            if (!string.IsNullOrWhiteSpace(id))
            {
                try { zone = TimeZoneInfo.FindSystemTimeZoneById(id); }
                catch (TimeZoneNotFoundException) { }
                catch (InvalidTimeZoneException) { }
            }

            // Keep serving the last known zone if the site stops reporting one.
            _zone = zone ?? _zone ?? throw new StudioException(502, "site_timezone", "The studio's time zone is unknown.");
            _loaded = DateTimeOffset.UtcNow;
            return _zone;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Re-reads an SDK value as site-local wall-clock time and attaches the true offset.</summary>
    public static DateTimeOffset FromSdk(DateTimeOffset value, TimeZoneInfo zone)
        => AtLocal(value.DateTime, zone);

    public static DateTimeOffset AtLocal(DateTime local, TimeZoneInfo zone)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local)) local = local.AddHours(1);
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    public static DateTimeOffset ToSite(DateTimeOffset instant, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(instant, zone);

    public static DateOnly TodayAt(TimeZoneInfo zone)
        => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);

    /// <summary>A calendar day as the date-only instant the provider compares (time is ignored there).</summary>
    public static DateTimeOffset Day(DateOnly day) => new(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    /// <summary>The last moment of a calendar day, for range ends: the provider reads the clock value and ignores the offset.</summary>
    public static DateTimeOffset DayEnd(DateOnly day) => new(day.ToDateTime(new TimeOnly(23, 59, 59)), TimeSpan.Zero);
}
