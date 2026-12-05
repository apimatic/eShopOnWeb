using System;
using System.Globalization;
using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.Studio;

internal static class StudioRequestHelpers
{
    /// <summary>The caller's identity comes from the JWT only.</summary>
    public static string Username(ClaimsPrincipal user)
    {
        var name = user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name)) throw new StudioException(401, "The token does not identify a user.");
        return name;
    }

    public static DateOnly? ParseDate(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return d;
        // A full date-time is accepted too; its calendar date is what counts.
        if (DateTimeOffset.TryParse(value.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var dto))
            return DateOnly.FromDateTime(dto.DateTime);
        throw new StudioException(400, $"'{name}' must be a date like 2026-12-31.");
    }

    public static int? ParseInt(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)) return i;
        throw new StudioException(400, $"'{name}' must be a whole number.");
    }

    public static long ParseBookingId(string value)
    {
        if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > 0) return id;
        throw new StudioException(400, "'bookingId' must be a positive whole number.");
    }
}
