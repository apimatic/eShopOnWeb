using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Payments;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>One shared mapping from payment failures to HTTP answers, so every endpoint reports them the same way.</summary>
public static class PaymentResults
{
    public static string Buyer(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? throw new PaymentException(401, "unauthorized", "The token carries no user identity.");

    public static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (PaymentException ex)
        {
            return Results.Json(new { code = ex.Code, message = ex.Message, issue = ex.Issue, paypalDebugId = ex.DebugId, outcomeUnknown = ex.OutcomeUnknown ? true : (bool?)null },
                statusCode: ex.StatusCode);
        }
    }
}
