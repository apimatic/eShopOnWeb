using System;
using System.Globalization;
using System.Security.Claims;
using Microsoft.eShopWeb.PublicApi.Studio;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

internal static class StudioHelpers
{
    /// <summary>Parses a calendar date (yyyy-MM-dd; the date part of a date-time is accepted).</summary>
    public static DateOnly? ParseDate(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var text = value.Trim();
        var t = text.IndexOf('T');
        if (t > 0) text = text[..t];
        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) return date;
        throw new StudioException(400, $"'{name}' must be a date like 2025-01-31.");
    }

    public static string UserName(ClaimsPrincipal user) =>
        user.Identity?.Name ?? throw new StudioException(401, "The token carries no user name.");
}
