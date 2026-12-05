using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Requests.SiteApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The studio's own clock. Mindbody sends class and appointment times as site-local wall-clock values with no
/// offset; the SDK parses an offset-less value as UTC, so the wall clock of a parsed value IS the site-local time.
/// Everything shown to shoppers is built from the site time zone (never the host's zone, never the parsed offset),
/// so daylight-saving changes come out right.
/// </summary>
public class SiteClock
{
    public const string IsoFormat = "yyyy-MM-ddTHH:mm:sszzz";
    private readonly StudioGateway _gateway;

    public SiteClock(StudioGateway gateway) => _gateway = gateway;

    public async Task<TimeZoneInfo> ZoneAsync(CancellationToken ct)
    {
        // Cached for 6 hours so a changed site setting is picked up without a restart.
        return await _gateway.CachedAsync("site-tz", TimeSpan.FromHours(6), async () =>
        {
            var response = await _gateway.ReadAsync(token => _gateway.Client.SiteApi.GetSites(
                new GetSitesOperationRequest { Authorization = token },
                // GetSites declares no SiteId header of its own; without one Mindbody refuses the staff token.
                new RequestOptions { Headers = [new HeaderParam("siteId", _gateway.SiteId)] }, ct), ct);
            var id = response.Sites?.Count > 0 ? response.Sites[0].TimeZone : null;
            if (string.IsNullOrWhiteSpace(id))
                throw new StudioException(502, "The studio did not report its time zone.", "studio_bad_response");
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                throw new StudioException(502, "The studio's time zone is not supported by this server.", "studio_bad_response", ex);
            }
        });
    }

    public async Task<DateTime> LocalNowAsync(CancellationToken ct)
        => TimeZoneInfo.ConvertTime(DateTime.UtcNow, TimeZoneInfo.Utc, await ZoneAsync(ct));

    /// <summary>Formats a wire time (wall clock = site local) as ISO-8601 with the site's UTC offset on that date.</summary>
    public static string Iso(DateTime siteLocalWall, TimeZoneInfo zone)
    {
        var wall = DateTime.SpecifyKind(siteLocalWall, DateTimeKind.Unspecified);
        var offset = zone.IsInvalidTime(wall) ? zone.BaseUtcOffset : zone.GetUtcOffset(wall);
        return new DateTimeOffset(wall, offset).ToString(IsoFormat, CultureInfo.InvariantCulture);
    }

    /// <summary>Parses a from/to value: yyyy-MM-dd, or an ISO date-time with an offset (converted to the site-local date).</summary>
    public static DateOnly ParseDate(string? value, TimeZoneInfo zone, string name)
    {
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        if (value != null && value.Contains('T') &&
            DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
            return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(dto, zone).DateTime);
        throw new StudioException(400, $"'{name}' must be a date (yyyy-MM-dd) or an ISO-8601 date-time with an offset.", "invalid_date");
    }

    /// <summary>A date as the SDK sends a query date (the SDK serialises in UTC; Mindbody reads the wall clock).</summary>
    public static DateTimeOffset Query(DateOnly date, int hour = 0, int minute = 0, int second = 0)
        => new(date.ToDateTime(new TimeOnly(hour, minute, second)), TimeSpan.Zero);
}
