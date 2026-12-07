using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio site's time zone (Mindbody reports class and availability times as site-local wall-clock times
/// without an offset). Offsets are worked out per instant, so daylight-saving changes are honoured.
/// </summary>
public class SiteClock
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromHours(6);

    private readonly MindbodyGateway _gateway;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private TimeZoneInfo? _zone;
    private string? _zoneSiteId;
    private DateTimeOffset _loadedAt;

    public SiteClock(MindbodyGateway gateway) => _gateway = gateway;

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        var siteId = _gateway.SiteId;
        if (IsFresh(siteId)) return _zone!;
        await _lock.WaitAsync(ct);
        try
        {
            if (IsFresh(siteId)) return _zone!;
            if (!int.TryParse(siteId, out var id))
                throw StudioException.Unavailable("The studio site is not configured correctly.");

            var response = await _gateway.ReadAsync((c, ro, token) => _gateway.Client.SiteApi.GetSites(
                new GetSitesOperationRequest { RequestSiteIds = new[] { id } },
                // site info is public: a staff token for the site is refused here, so send none
                ro with { Headers = new[] { new HeaderParam("authorization", null) } }, token), ct);
            var name = response.Sites?.FirstOrDefault(s => s.Id == id)?.TimeZone ?? response.Sites?.FirstOrDefault()?.TimeZone;
            _zone = Resolve(name);
            _zoneSiteId = siteId;
            _loadedAt = DateTimeOffset.UtcNow;
            return _zone;
        }
        finally
        {
            _lock.Release();
        }
    }

    private bool IsFresh(string siteId) =>
        _zone != null && _zoneSiteId == siteId && DateTimeOffset.UtcNow - _loadedAt < CacheFor;

    private static TimeZoneInfo Resolve(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw StudioException.Unavailable("The studio did not report its time zone.");
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(name);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(name, out var windows) && windows != null)
                return TimeZoneInfo.FindSystemTimeZoneById(windows);
            if (TimeZoneInfo.TryConvertWindowsIdToIanaId(name, out var iana) && iana != null)
                return TimeZoneInfo.FindSystemTimeZoneById(iana);
            throw StudioException.Unavailable($"The studio's time zone '{name}' is not known to this server.", ex);
        }
    }

    /// <summary>The instant a site-local wall-clock time stands for, with the site's offset at that time.</summary>
    public static DateTimeOffset ToOffset(DateTime wallClock, TimeZoneInfo zone)
    {
        var local = DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified);
        TimeSpan offset;
        if (zone.IsAmbiguousTime(local))
            offset = zone.GetAmbiguousTimeOffsets(local).Max(); // the first of the two occurrences
        else
            offset = zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset);
    }

    /// <summary>The site-local wall-clock time of an instant.</summary>
    public static DateTime ToWallClock(DateTimeOffset instant, TimeZoneInfo zone) =>
        DateTime.SpecifyKind(TimeZoneInfo.ConvertTime(instant, zone).DateTime, DateTimeKind.Unspecified);

    public static DateOnly Today(TimeZoneInfo zone) => DateOnly.FromDateTime(ToWallClock(DateTimeOffset.UtcNow, zone));

    /// <summary>A date to send to Mindbody, which only compares the date: noon, so no offset can move the day.</summary>
    public static DateTimeOffset DateParam(DateOnly date) =>
        new(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
}
