using System;
using System.Security.Claims;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioEndpointSupport
{
    /// <summary>Runs a handler; a request the app cannot carry out answers with a 4xx (or 5xx) and a reason.</summary>
    public static async Task<IResult> Execute(Func<Task<IResult>> handler)
    {
        try
        {
            return await handler();
        }
        catch (MaxioException e)
        {
            return Refuse(e.Status, e.Message);
        }
    }

    public static IResult Refuse(int status, string reason) =>
        Results.Json(new ErrorDetails { StatusCode = status, Message = reason }, statusCode: status);

    /// <summary>The caller's identity comes from the JWT.</summary>
    public static string? UserName(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name;
}
