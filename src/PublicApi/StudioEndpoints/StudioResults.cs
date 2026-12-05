using System;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Studio;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

internal static class StudioResults
{
    /// <summary>Runs a studio operation; an expected refusal becomes its 4xx/5xx with the reason.</summary>
    public static async Task<IResult> Run<T>(Func<Task<T>> work, Func<T, IResult>? ok = null)
    {
        try
        {
            var result = await work();
            return ok is null ? Results.Ok(result) : ok(result);
        }
        catch (StudioException ex)
        {
            return Fail(ex.StatusCode, ex.Message);
        }
    }

    public static IResult Fail(int status, string message) =>
        Results.Text(new ErrorDetails { StatusCode = status, Message = message }.ToString(), "application/json", statusCode: status);
}
