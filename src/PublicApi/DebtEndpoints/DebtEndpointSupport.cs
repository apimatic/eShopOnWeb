using System;
using System.Security.Claims;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Spinwheel;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

internal static class DebtEndpointSupport
{
    public const string Tag = "DebtEndpoints";

    /// <summary>The signed-in shopper, from the JWT (the same identity baskets and orders use).</summary>
    public static string? BuyerId(ClaimsPrincipal user) =>
        user.Identity?.IsAuthenticated == true && !string.IsNullOrWhiteSpace(user.Identity.Name) ? user.Identity.Name : null;

    public static IResult Error(int statusCode, string message) =>
        Results.Json(new ErrorDetails { StatusCode = statusCode, Message = message }, statusCode: statusCode);

    /// <summary>
    /// Runs a debt-manager call for the signed-in shopper; a request it cannot carry out answers its 4xx
    /// with the reason, in the same shape as the API's other errors.
    /// </summary>
    public static async Task<IResult> Run(DebtRequest request, Func<string, Task<IResult>> action)
    {
        var buyerId = request.BuyerId;
        if (string.IsNullOrWhiteSpace(buyerId))
        {
            return Error(StatusCodes.Status401Unauthorized, "Sign in to use the debt manager.");
        }
        try
        {
            return await action(buyerId);
        }
        catch (DebtManagerException ex)
        {
            return Error(ex.StatusCode, ex.Reason);
        }
    }

    /// <summary>Debt data is personal financial data: never let a cache keep it.</summary>
    public static TBuilder NoStore<TBuilder>(this TBuilder builder) where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return await next(context);
        });
}
