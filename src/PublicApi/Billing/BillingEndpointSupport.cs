using System;
using System.Security.Claims;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class BillingEndpointSupport
{
    /// <summary>The caller's identity as carried in the JWT.</summary>
    public static string? Caller(this ClaimsPrincipal user) => user.FindFirst(ClaimTypes.Name)?.Value;

    /// <summary>Runs a handler and reports a refusal as a 4xx/5xx with a reason.</summary>
    public static async Task<IResult> Run<T>(Func<Task<T>> handler, int successStatus = 200)
    {
        try
        {
            var result = await handler();
            return successStatus == 201 ? Results.Json(result, statusCode: 201) : Results.Ok(result);
        }
        catch (BillingException ex)
        {
            return Results.Json(new ErrorDetails { StatusCode = ex.StatusCode, Message = ex.Message }, statusCode: ex.StatusCode);
        }
    }
}
