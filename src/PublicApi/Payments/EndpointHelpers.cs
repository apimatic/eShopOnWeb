using System;
using System.Globalization;
using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class EndpointHelpers
{
    public static string GetBuyerId(ClaimsPrincipal user)
    {
        var name = user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new PaymentValidationException("The authenticated caller identity is missing.");
        }
        return name;
    }

    public static DateTimeOffset ParseIsoDateTime(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new PaymentValidationException($"Query parameter '{name}' is required and must be an ISO-8601 date-time.");
        }
        if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            throw new PaymentValidationException($"Query parameter '{name}' must be a valid ISO-8601 date-time.");
        }
        return parsed;
    }
}
