using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Hooks;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Striped async locks: one request per shopper (or booking key) at a time, with bounded memory.</summary>
public class StudioLocks
{
    private readonly SemaphoreSlim[] _stripes = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public async Task<IDisposable> AcquireAsync(string key, CancellationToken ct)
    {
        var stripe = _stripes[(uint)StringComparer.OrdinalIgnoreCase.GetHashCode(key) % (uint)_stripes.Length];
        await stripe.WaitAsync(ct);
        return new Releaser(stripe);
    }

    private sealed class Releaser(SemaphoreSlim s) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) s.Release();
        }
    }
}

/// <summary>Site-wide facts: the site time zone (cached) and the session types / locations / referral types.</summary>
public class StudioSiteFacts
{
    private static readonly TimeSpan TimeZoneTtl = TimeSpan.FromHours(6);
    private static readonly TimeSpan ListTtl = TimeSpan.FromMinutes(5);

    private readonly MindbodyGateway _gateway;
    private readonly ILogger<StudioSiteFacts> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private TimeZoneInfo? _tz;
    private DateTimeOffset _tzAt;
    private (DateTimeOffset At, List<SessionType> Items)? _sessionTypes;
    private (DateTimeOffset At, List<Location> Items)? _locations;
    private (DateTimeOffset At, List<string> Items)? _referrals;

    public StudioSiteFacts(MindbodyGateway gateway, ILogger<StudioSiteFacts> logger)
    {
        _gateway = gateway;
        _logger = logger;
    }

    public async Task<TimeZoneInfo> GetTimeZoneAsync(CancellationToken ct)
    {
        if (_tz is not null && DateTimeOffset.UtcNow - _tzAt < TimeZoneTtl) return _tz;
        await _lock.WaitAsync(ct);
        try
        {
            if (_tz is not null && DateTimeOffset.UtcNow - _tzAt < TimeZoneTtl) return _tz;
            var siteId = _gateway.SiteId;
            var sites = await _gateway.CallAsync((token, c) => _gateway.Client.SiteApi.GetSites(
                new GetSitesOperationRequest { Authorization = token, RequestSiteIds = [int.Parse(siteId)] },
                new RequestOptions { Hooks = [SdkHook.OnRequest((req, _) => { req.Headers.TryAddWithoutValidation("SiteId", siteId); })] },
                c), ct);
            var name = sites.Sites?.FirstOrDefault()?.TimeZone;
            if (string.IsNullOrWhiteSpace(name))
                throw new StudioException(HttpStatusCode.BadGateway, "The studio's time zone is unknown.");
            try
            {
                _tz = TimeZoneInfo.FindSystemTimeZoneById(name);
            }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                _logger.LogError(ex, "Unknown studio time zone {TimeZone}", name);
                throw new StudioException(HttpStatusCode.BadGateway, "The studio's time zone is unknown.", ex);
            }
            _tzAt = DateTimeOffset.UtcNow;
            return _tz;
        }
        finally { _lock.Release(); }
    }

    /// <summary>Mindbody reports class/appointment times as site wall-clock time without an offset; the SDK reads them as UTC.
    /// This puts the wall clock back in the site's time zone and returns the real instant with the site's UTC offset.</summary>
    public static DateTimeOffset FromSiteWallClock(DateTimeOffset sdkValue, TimeZoneInfo tz)
    {
        var wall = DateTime.SpecifyKind(sdkValue.DateTime, DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, tz.GetUtcOffset(wall));
    }

    /// <summary>The site wall clock of an instant, written as a UTC value: Mindbody reads the wall clock of an appointment
    /// start and ignores the offset, so the offset must not shift it.</summary>
    public static DateTimeOffset ToSiteWallClockAsUtc(DateTimeOffset instant, TimeZoneInfo tz)
        => new(DateTime.SpecifyKind(TimeZoneInfo.ConvertTime(instant, tz).DateTime, DateTimeKind.Unspecified), TimeSpan.Zero);

    /// <summary>A calendar day as a query-string date. The SDK sends it as a UTC instant and Mindbody reads it in the site
    /// time zone, so midnight UTC lands on the previous day; site-local noon is on the intended day either way.</summary>
    public static DateTimeOffset DateParam(DateOnly day, TimeZoneInfo tz)
    {
        var noon = DateTime.SpecifyKind(day.ToDateTime(new TimeOnly(12, 0)), DateTimeKind.Unspecified);
        return new DateTimeOffset(noon, tz.GetUtcOffset(noon)).ToUniversalTime();
    }

    public async Task<List<SessionType>> GetSessionTypesAsync(CancellationToken ct)
    {
        if (_sessionTypes is { } c && DateTimeOffset.UtcNow - c.At < ListTtl) return c.Items;
        var siteId = _gateway.SiteId;
        var items = await _gateway.ReadAllAsync<SessionType>(async (token, limit, offset, cc) =>
        {
            var r = await _gateway.Client.SiteApi.GetSessionTypes(new GetSessionTypesOperationRequest
            {
                SiteId = siteId, Authorization = token, RequestOnlineOnly = true, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: cc);
            return (r.SessionTypes, r.PaginationResponse);
        }, ct);
        _sessionTypes = (DateTimeOffset.UtcNow, items);
        return items;
    }

    public async Task<List<Location>> GetLocationsAsync(CancellationToken ct)
    {
        if (_locations is { } c && DateTimeOffset.UtcNow - c.At < ListTtl) return c.Items;
        var siteId = _gateway.SiteId;
        var items = await _gateway.ReadAllAsync<Location>(async (token, limit, offset, cc) =>
        {
            var r = await _gateway.Client.SiteApi.GetLocations(new GetLocationsOperationRequest
            {
                SiteId = siteId, Authorization = token, RequestLimit = limit, RequestOffset = offset,
            }, cancellationToken: cc);
            return (r.Locations, r.PaginationResponse);
        }, ct);
        _locations = (DateTimeOffset.UtcNow, items);
        return items;
    }

    public async Task<List<string>> GetReferralTypesAsync(CancellationToken ct)
    {
        if (_referrals is { } c && DateTimeOffset.UtcNow - c.At < ListTtl) return c.Items;
        var siteId = _gateway.SiteId;
        var r = await _gateway.CallAsync((token, cc) => _gateway.Client.ClientApi.GetClientReferralTypes(
            new MindbodyPublicApi.Requests.ClientApi.GetClientReferralTypesOperationRequest { SiteId = siteId, Authorization = token },
            cancellationToken: cc), ct);
        var items = (r.ReferralTypes ?? []).ToList();
        _referrals = (DateTimeOffset.UtcNow, items);
        return items;
    }

    public async Task<IReadOnlyList<string>> GetRequiredClientFieldsAsync(CancellationToken ct)
    {
        var siteId = _gateway.SiteId;
        var r = await _gateway.CallAsync((token, cc) => _gateway.Client.ClientApi.GetRequiredClientFields(
            new MindbodyPublicApi.Requests.ClientApi.GetRequiredClientFieldsRequest { SiteId = siteId, Authorization = token },
            cancellationToken: cc), ct);
        return r.RequiredClientFields ?? [];
    }
}
