using System;
using System.Globalization;
using System.Linq;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Date/time handling: every time that leaves the API is an ISO-8601 date-time with a UTC offset.</summary>
public static class StudioTime
{
    /// <summary>
    /// The studio reports class and availability times as site-local clock readings with no offset.
    /// The SDK parses them with the host's offset, which is wrong, so only the clock reading is trusted
    /// and the site zone supplies the real offset.
    /// </summary>
    public static DateTimeOffset FromSiteLocal(DateTimeOffset parsed, TimeZoneInfo site) =>
        FromSiteLocal(parsed.DateTime, site);

    public static DateTimeOffset FromSiteLocal(DateTime local, TimeZoneInfo site)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (site.IsInvalidTime(local))
            local = local.AddHours(1);   // a clock reading inside a DST gap: the next valid reading
        var offset = site.IsAmbiguousTime(local)
            ? site.GetAmbiguousTimeOffsets(local).Max()   // the earlier instant
            : site.GetUtcOffset(local);
        return new DateTimeOffset(local, offset);
    }

    public static DateOnly Today(TimeZoneInfo site, DateTimeOffset now) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, site).DateTime);

    /// <summary>Accepts yyyy-MM-dd or an ISO-8601 date-time with an offset; the date is read in the site zone.</summary>
    public static bool TryParseDate(string? text, TimeZoneInfo site, out DateOnly date)
    {
        date = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        text = text.Trim();
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
            return true;
        var hasOffset = text.EndsWith("Z", StringComparison.OrdinalIgnoreCase) || text.LastIndexOfAny(new[] { '+', '-' }) > 9;
        if (hasOffset && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
        {
            date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(dto, site).DateTime);
            return true;
        }
        return false;
    }

    /// <summary>Site-local midnight at the start of a day, with the offset in force then.</summary>
    public static DateTimeOffset StartOfDay(DateOnly day, TimeZoneInfo site) =>
        FromSiteLocal(day.ToDateTime(TimeOnly.MinValue), site);

    public static DateTimeOffset EndOfDay(DateOnly day, TimeZoneInfo site) =>
        FromSiteLocal(day.ToDateTime(new TimeOnly(23, 59, 59)), site);
}
