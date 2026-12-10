using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public record StudioError(string Reason, string Code);

public static class StudioResults
{
    /// <summary>Runs a studio call; whatever the app cannot carry out answers a 4xx with a reason.</summary>
    public static async Task<IResult> Run<T>(Func<Task<T>> call)
    {
        try
        {
            return Results.Ok(await call());
        }
        catch (StudioException ex)
        {
            return Results.Json(new StudioError(ex.Message, ex.Code), statusCode: ex.Status);
        }
    }

    public static async Task<IResult> Run(Func<Task> call)
    {
        try
        {
            await call();
            return Results.Ok(new { status = "canceled" });
        }
        catch (StudioException ex)
        {
            return Results.Json(new StudioError(ex.Message, ex.Code), statusCode: ex.Status);
        }
    }

    public static string UserName(ClaimsPrincipal user) =>
        user.Identity?.Name ?? throw new StudioException(401, "no_identity", "The token carries no user name.");
}
