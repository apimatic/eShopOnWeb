using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class BillingResults
{
    /// <summary>Runs an endpoint body; a request the app cannot carry out answers with its 4xx/5xx and a reason.</summary>
    public static async Task<IResult> RunAsync(Func<Task<IResult>> body)
    {
        try
        {
            return await body();
        }
        catch (BillingException ex)
        {
            return Results.Json(new { statusCode = ex.StatusCode, message = ex.Message }, statusCode: ex.StatusCode);
        }
    }

    public static IResult Bad(string message) =>
        Results.Json(new { statusCode = 400, message }, statusCode: 400);
}
