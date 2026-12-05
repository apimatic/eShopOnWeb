using System;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio's time zone. Mindbody sends class and availability times as site-local wall-clock text
/// without an offset, and the SDK reads such text as UTC; everything is re-anchored to the site zone here
/// so every time the app returns carries its real UTC offset.
/// </summary>
public class StudioClock
{
    private static readonly TimeSpan Refresh = TimeSpan.FromHours(24);

    private readonly MindbodyGateway _gateway;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _loadedAt;

    public StudioClock(MindbodyGateway gateway)
    {
        _gateway = gateway;
    }

    public async Task<TimeZoneInfo> ZoneAsync(CancellationToken ct)
    {
        if (_zone is not null && DateTimeOffset.UtcNow - _loadedAt < Refresh) return _zone;
        await _lock.WaitAsync(ct);
        try
        {
            if (_zone is not null && DateTimeOffset.UtcNow - _loadedAt < Refresh) return _zone;
            try
            {
                var siteId = _gateway.SiteId;
                var request = new GetSitesOperationRequest
                {
                    RequestSiteIds = int.TryParse(siteId, out var id) ? [id] : null,
                };
                // GetSites has no siteId member: the header goes on through the per-call options.
                var response = await _gateway.WithStaffToken(
                    token => _gateway.Client.SiteApi.GetSites(
                        request with { Authorization = token },
                        new RequestOptions { Headers = [new HeaderParam("siteId", siteId)] },
                        ct),
                    ct);
                var site = response.Sites is { Count: > 0 } s ? s[0] : null;
                var zone = Resolve(site?.TimeZone);
                if (zone is null)
                    throw StudioException.Unavailable("The studio's time zone could not be determined.");
                _zone = zone;
                _loadedAt = DateTimeOffset.UtcNow;
                return zone;
            }
            catch (Exception ex) when (ex is not StudioException && ex is not OperationCanceledException)
            {
                // keep serving with the last known zone when a refresh fails
                if (_zone is not null) return _zone;
                throw _gateway.Translate(ex);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    private static TimeZoneInfo? Resolve(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception)
        {
            // try the other id family (Windows <-> IANA)
        }

        try
        {
            if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana)) return TimeZoneInfo.FindSystemTimeZoneById(iana);
            if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var win)) return TimeZoneInfo.FindSystemTimeZoneById(win);
        }
        catch (Exception)
        {
            // unknown id
        }

        return null;
    }

    public static DateOnly Today(TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);

    public static DateTimeOffset Now(TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone);

    /// <summary>A wall-clock moment of the site, with the site's offset on that date.</summary>
    public static DateTimeOffset AtSite(DateOnly day, TimeSpan timeOfDay, TimeZoneInfo zone)
    {
        var local = DateTime.SpecifyKind(day.ToDateTime(TimeOnly.MinValue).Add(timeOfDay), DateTimeKind.Unspecified);
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    /// <summary>
    /// Re-anchors a time the SDK parsed. Text without an offset arrives as offset 0 and is the site's wall clock;
    /// a real offset is an instant and is converted to the site's offset.
    /// </summary>
    public static DateTimeOffset ToSite(DateTimeOffset parsed, TimeZoneInfo zone)
    {
        if (parsed.Offset == TimeSpan.Zero)
        {
            var local = DateTime.SpecifyKind(parsed.DateTime, DateTimeKind.Unspecified);
            return new DateTimeOffset(local, zone.GetUtcOffset(local));
        }

        return TimeZoneInfo.ConvertTime(parsed, zone);
    }

    /// <summary>The site-local calendar day of an already anchored time.</summary>
    public static DateOnly DayOf(DateTimeOffset siteTime) => DateOnly.FromDateTime(siteTime.DateTime);
}
