using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

internal static class PaymentEndpointSupport
{
    /// <summary>The caller's identity: the existing JWT carries the user name as ClaimTypes.Name (also used as Order.BuyerId).</summary>
    public static string Buyer(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name
        ?? throw new PaymentException(401, "unauthenticated", "The token carries no user identity.");

    /// <summary>One mapping of failure kind to HTTP outcome for every payment endpoint; bodies are caller-safe.</summary>
    public static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (PaymentException ex)
        {
            return Results.Json(new PaymentError(ex.Code, ex.Message, ex.DebugId, ex.OutcomeUnknown), statusCode: ex.StatusCode);
        }
    }
}

public record PaymentError(string Code, string Message, string? DebugId, bool OutcomeUnknown);
