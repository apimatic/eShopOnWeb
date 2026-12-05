using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public static class BillingEndpointSupport
{
    /// <summary>Runs a handler and answers a refusal as its status code with a reason.</summary>
    public static async Task<IResult> Guard(Func<Task<IResult>> handler)
    {
        try
        {
            return await handler();
        }
        catch (BillingException ex)
        {
            return Results.Json(new { statusCode = ex.Status, message = ex.Message }, statusCode: ex.Status);
        }
    }

    public static IResult Refuse(int status, string message)
        => Results.Json(new { statusCode = status, message }, statusCode: status);

    /// <summary>The caller's user name as carried by the JWT.</summary>
    public static string? UserName(ClaimsPrincipal user) => user.Identity?.Name ?? user.FindFirstValue(ClaimTypes.Name);

    public static bool TryParseDate(string? text, out DateOnly date)
        => DateOnly.TryParseExact(text?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
}
