using System;
using System.Security.Claims;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public static class BillingResults
{
    /// <summary>The caller's identity from the JWT (the only identity claim the token carries is the name).</summary>
    public static string? UserName(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name);

    /// <summary>Runs a billing handler; a request the app cannot carry out becomes a 4xx/5xx with a reason.</summary>
    public static async Task<IResult> RunAsync<T>(Func<Task<T>> handler, Func<T, IResult>? ok = null)
    {
        try
        {
            var value = await handler();
            return ok != null ? ok(value) : Results.Ok(value);
        }
        catch (BillingException ex)
        {
            return Error(ex.Status, ex.Message);
        }
    }

    public static IResult Error(int status, string reason) => Results.Content(
        new ErrorDetails { StatusCode = status, Message = reason }.ToString(), "application/json", statusCode: status);
}
