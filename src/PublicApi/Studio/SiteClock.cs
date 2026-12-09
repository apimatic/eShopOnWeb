using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The studio site's local time: every day boundary and every offset returned to the app comes from here.</summary>
public sealed class SiteTime
{
    private readonly TimeZoneInfo? _zone;
    private readonly TimeSpan _fixedOffset;

    public SiteTime(TimeZoneInfo zone) => _zone = zone;
    public SiteTime(TimeSpan fixedOffset) => _fixedOffset = fixedOffset;

    public DateTimeOffset ToSite(DateTimeOffset instant) =>
        _zone is null ? instant.ToOffset(_fixedOffset) : TimeZoneInfo.ConvertTime(instant, _zone);

    /// <summary>A time Mindbody wrote as site wall-clock time. The SDK gives an offset-less time the host machine's
    /// offset, which is wrong, so only the wall-clock part is trusted and the site's own offset is attached.</summary>
    public DateTimeOffset? FromWall(DateTimeOffset? value) =>
        value is null ? null : Attach(value.Value.DateTime) ?? value;

    public DateTimeOffset Now => ToSite(DateTimeOffset.UtcNow);

    public DateOnly Today => DateOnly.FromDateTime(Now.DateTime);

    public DateOnly DateOf(DateTimeOffset instant) => DateOnly.FromDateTime(ToSite(instant).DateTime);

    /// <summary>Gives a site-local wall-clock time its offset; null when that wall time does not exist (clock change).</summary>
    public DateTimeOffset? Attach(DateTime wall)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (_zone is null) return new DateTimeOffset(wall, _fixedOffset);
        if (_zone.IsInvalidTime(wall)) return null;
        var offset = _zone.IsAmbiguousTime(wall)
            ? _zone.GetAmbiguousTimeOffsets(wall).Max() // the earlier of the two occurrences
            : _zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset);
    }

    /// <summary>The first instant of a site-local day.</summary>
    public DateTimeOffset StartOfDay(DateOnly day)
    {
        for (var hour = 0; hour < 4; hour++)
        {
            var attached = Attach(day.ToDateTime(new TimeOnly(hour, 0)));
            if (attached is not null) return attached.Value;
        }
        return Attach(day.ToDateTime(TimeOnly.MinValue.AddHours(4)))!.Value;
    }
}

/// <summary>
/// Finds and caches the site's time zone from the site's own setting. Mindbody writes class and visit times
/// as the site's wall-clock time without an offset, so every such time is read through this zone.
/// </summary>
public sealed class SiteClock
{
    private static readonly TimeSpan Refresh = TimeSpan.FromHours(1);

    private readonly MindbodyGateway _gateway;
    private readonly ILogger<SiteClock> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private SiteTime? _current;
    private DateTimeOffset _resolvedAt;

    public SiteClock(MindbodyGateway gateway, ILogger<SiteClock> logger)
    {
        _gateway = gateway;
        _logger = logger;
    }

    public async Task<SiteTime> GetAsync(CancellationToken ct)
    {
        if (_current is { } c && DateTimeOffset.UtcNow - _resolvedAt < Refresh) return c;

        await _lock.WaitAsync(ct);
        try
        {
            if (_current is { } c2 && DateTimeOffset.UtcNow - _resolvedAt < Refresh) return c2;
            var resolved = await ResolveAsync(ct);
            if (resolved is null)
            {
                if (_current is { } stale) return stale; // keep running on the last known zone
                throw new StudioException(503, "The studio's time zone is not known right now. Please try again.");
            }
            _current = resolved;
            _resolvedAt = DateTimeOffset.UtcNow;
            return resolved;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<SiteTime?> ResolveAsync(CancellationToken ct)
    {
        if (!int.TryParse(_gateway.SiteId, System.Globalization.CultureInfo.InvariantCulture, out var siteId))
            throw new StudioException(503, "The studio site is not configured correctly.");

        // GetSites has no siteId member on its request record; the header the token is checked against goes in per call.
        var perCall = new MindbodyPublicApi.Core.RequestOptions
        {
            Headers = [new MindbodyPublicApi.Core.Models.HeaderParam("siteId", _gateway.SiteId)],
        };
        var sites = await _gateway.CallAsync("GetSites", token => _gateway.Client.GetSitesViaHeader(token, siteId, perCall, ct), ct);

        var name = sites.Sites?.FirstOrDefault(s => s.Id == siteId)?.TimeZone ?? sites.Sites?.FirstOrDefault()?.TimeZone;
        if (FindZone(name) is { } zone) return new SiteTime(zone);

        // Never guess a zone: every offset the app returns depends on it.
        _logger.LogError("Site time zone '{TimeZone}' is not a zone this host knows", name);
        return null;
    }

    private static TimeZoneInfo? FindZone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
        }
        if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out var win) && win is not null)
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(win); }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        }
        if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana) && iana is not null)
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(iana); }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        }
        return null;
    }
}

internal static class GetSitesExtension
{
    public static Task<MindbodyPublicApi.Models.GetSitesResponse> GetSitesViaHeader(
        this MindbodyPublicApi.MindbodyPublicApiClient client, string token, int siteId,
        MindbodyPublicApi.Core.RequestOptions options, CancellationToken ct) =>
        client.SiteApi.GetSites(new MindbodyPublicApi.Requests.SiteApi.GetSitesOperationRequest
        {
            Authorization = token,
            RequestSiteIds = [siteId],
        }, options, ct);
}
