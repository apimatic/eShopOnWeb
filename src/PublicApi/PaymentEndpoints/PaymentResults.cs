using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Shared mapping of payment failures onto HTTP answers, so every endpoint treats them the same way.</summary>
public static class PaymentResults
{
    public static string Shopper(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name ?? throw new PaymentException(401, "no_identity", "The token carries no shopper identity.");

    public static async Task<IResult> RunAsync(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (PaymentException ex)
        {
            return Results.Json(new { statusCode = ex.StatusCode, code = ex.Code, message = ex.Message, paypalDebugId = ex.DebugId },
                statusCode: ex.StatusCode);
        }
    }
}
