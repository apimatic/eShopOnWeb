using System;
using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

internal static class EndpointHelpers
{
    /// <summary>The caller's identity comes from the JWT; never from the request.</summary>
    public static string UserName(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? throw new PaymentException(401, "unauthenticated", "The token carries no user name.");

    public static IResult Problem(PaymentException ex) => Results.Json(new
    {
        statusCode = ex.HttpStatus,
        code = ex.Code,
        message = ex.Message,
        outcomeUnknown = ex.OutcomeUnknown ? true : (bool?)null,
        paypalDebugId = ex.DebugId,
    }, statusCode: ex.HttpStatus);

    public static DateTimeOffset? ParseInstant(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d) ? d : null;
}
