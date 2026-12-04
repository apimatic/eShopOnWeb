using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

internal static class BillingResults
{
    /// <summary>Runs a billing call; a refusal becomes its 4xx/5xx status with the reason.</summary>
    public static async Task<IResult> Run<T>(Func<Task<T>> call, Func<T, IResult>? ok = null)
    {
        try
        {
            var value = await call();
            return ok != null ? ok(value) : Results.Ok(value);
        }
        catch (BillingException ex)
        {
            return Refuse(ex.StatusCode, ex.Message);
        }
    }

    public static IResult Refuse(int status, string message) =>
        Results.Json(new { statusCode = status, message }, statusCode: status);

    /// <summary>The shopper identity comes from the JWT, never from the request.</summary>
    public static string? Shopper(ClaimsPrincipal user) => user.Identity?.Name;
}
