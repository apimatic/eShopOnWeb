using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio's own clock. Mindbody sends class and session times as offset-less wall-clock in the site's time zone
/// (verified against the sandbox) and the SDK labels them with whatever offset the host machine happens to have, so the label
/// is discarded and the wall-clock re-labelled with the site's real offset for that instant. This is the only place that converts.
/// </summary>
public sealed class SiteClock
{
    private static readonly TimeSpan Ttl = TimeSpan.FromHours(6);
    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenProvider _tokens;
    private readonly MindbodySettings _settings;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TimeZoneInfo? _zone;
    private DateTimeOffset _loaded;

    public SiteClock(MindbodyPublicApiClient client, StaffTokenProvider tokens, IOptions<MindbodySettings> settings)
    {
        _client = client;
        _tokens = tokens;
        _settings = settings.Value;
    }

    public async Task<TimeZoneInfo> GetZoneAsync(CancellationToken ct)
    {
        if (_zone is not null && DateTimeOffset.UtcNow - _loaded < Ttl) return _zone;
        await _gate.WaitAsync(ct);
        try
        {
            if (_zone is not null && DateTimeOffset.UtcNow - _loaded < Ttl) return _zone;
            try
            {
                var auth = await _tokens.GetAsync(ct);
                // GetSites has no SiteId member on its request record; the site is named by the header.
                var response = await _client.SiteApi.GetSites(
                    new GetSitesOperationRequest { Authorization = auth, RequestSiteIds = [int.Parse(_settings.SiteId!)] },
                    new RequestOptions { Headers = [new HeaderParam("SiteId", _settings.SiteId)] }, ct);
                var id = response.Sites?.Count > 0 ? response.Sites[0].TimeZone : null;
                if (string.IsNullOrWhiteSpace(id)) throw new StudioException(502, "StudioClock", "The studio did not report its time zone.");
                _zone = TimeZoneInfo.FindSystemTimeZoneById(id);
                _loaded = DateTimeOffset.UtcNow;
            }
            catch (Exception ex) when (_zone is not null && ex is not OperationCanceledException)
            {
                _loaded = DateTimeOffset.UtcNow;   // keep the last good zone for another interval
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not StudioException)
            {
                throw ex is TimeZoneNotFoundException or InvalidTimeZoneException
                    ? new StudioException(502, "StudioClock", "The studio's time zone is not known to this server.", ex)
                    : StudioErrors.Translate(ex);
            }
            return _zone!;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<DateOnly> TodayAsync(CancellationToken ct)
    {
        var zone = await GetZoneAsync(ct);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);
    }

    /// <summary>Site wall-clock (the DateTime part, whatever offset the SDK labelled it with) to a time carrying the site's true offset.</summary>
    public static DateTimeOffset FromWallClock(TimeZoneInfo zone, DateTime wall)
    {
        wall = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);       // spring-forward gap
        TimeSpan offset;
        if (zone.IsAmbiguousTime(wall))
        {
            var offsets = zone.GetAmbiguousTimeOffsets(wall);
            offset = offsets[0] > offsets[1] ? offsets[0] : offsets[1];   // the earlier occurrence
        }
        else
        {
            offset = zone.GetUtcOffset(wall);
        }
        return new DateTimeOffset(wall, offset);
    }

    public static DateTimeOffset ToSiteOffset(TimeZoneInfo zone, DateTimeOffset parsed) => FromWallClock(zone, parsed.DateTime);

    /// <summary>A calendar date as the SDK should send it: midnight UTC of that date, so the date cannot shift on the wire.</summary>
    public static DateTimeOffset DateParam(DateOnly d) => new(d.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
}
