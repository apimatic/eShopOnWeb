using System;
using System.Security.Claims;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

internal static class MaxioEndpointSupport
{
    public const string Tag = "MaxioBillingEndpoints";

    /// <summary>The caller's user name, taken from the JWT only.</summary>
    public static string? CallerName(ClaimsPrincipal user) => user.FindFirst(ClaimTypes.Name)?.Value;

    /// <summary>Runs the action; a refusal becomes its 4xx/5xx status with the reason.</summary>
    public static async Task<IResult> RunAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (BillingException ex)
        {
            return Fail(ex.StatusCode, ex.Message);
        }
    }

    public static IResult Fail(int status, string message) =>
        Results.Json(new ErrorDetails { StatusCode = status, Message = message }, statusCode: status);
}
