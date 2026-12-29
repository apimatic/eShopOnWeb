using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

internal static class PaymentEndpointSupport
{
    /// <summary>The shopper's identity: the name claim in the JWT issued by /api/authenticate.</summary>
    public static string Caller(ClaimsPrincipal user) =>
        user.Identity?.Name ?? user.FindFirstValue(ClaimTypes.Name) ?? throw new PaymentException(401, "The token carries no user identity.");

    /// <summary>Runs a handler and turns a <see cref="PaymentException"/> into a problem response with its own status.</summary>
    public static async Task<IResult> RunAsync(Func<Task<IResult>> handler)
    {
        try
        {
            return await handler();
        }
        catch (PaymentException ex)
        {
            return Results.Json(new { statusCode = ex.Status, message = ex.Message, payPalDebugId = ex.DebugId }, statusCode: ex.Status);
        }
    }
}
