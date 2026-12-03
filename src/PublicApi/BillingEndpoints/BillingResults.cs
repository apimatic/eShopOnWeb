using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

public static class BillingResults
{
    /// <summary>Runs a billing call and turns a refusal into a 4xx (or 502/202) answer carrying the reason.</summary>
    public static async Task<IResult> Run<T>(Func<Task<T>> call, Func<T, IResult>? ok = null)
    {
        try
        {
            var value = await call();
            return ok is null ? Results.Ok(value) : ok(value);
        }
        catch (BillingException ex)
        {
            if (ex.StatusCode == 202)
                return Results.Json(new { message = ex.Message }, statusCode: 202);
            return Results.Problem(detail: ex.Message, statusCode: ex.StatusCode, title: ex.Message);
        }
    }
}
