using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Payments;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public static class ApiResults
{
    /// <summary>One mapping from failure kind to outcome, shared by every payment endpoint.</summary>
    public static async Task<IResult> Run(Func<Task<object>> action)
    {
        try
        {
            return Results.Ok(await action());
        }
        catch (PaymentException ex)
        {
            return Results.Json(new { error = ex.Code, message = ex.Message, debugId = ex.DebugId }, statusCode: ex.Status);
        }
    }

    public static string? UserName(ClaimsPrincipal user) => user.Identity?.Name;
}
