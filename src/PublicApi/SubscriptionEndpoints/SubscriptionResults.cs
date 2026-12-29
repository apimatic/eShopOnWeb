using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionResults
{
    /// <summary>One mapping of subscription failures to HTTP results, shared by every endpoint.</summary>
    public static async Task<IResult> Run<T>(Func<Task<T>> call)
    {
        try
        {
            return Results.Ok(await call());
        }
        catch (SubscriptionException ex)
        {
            return Results.Json(new { error = ex.Message }, statusCode: (int)ex.Status);
        }
    }
}
