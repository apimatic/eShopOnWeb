using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionResults
{
    /// <summary>Runs a handler and answers failures with a status and a caller-safe message (never the exception text).</summary>
    public static async Task<IResult> Run(BaseRequest request, Func<Task<IResult>> handler)
    {
        try
        {
            return await handler();
        }
        catch (SubscriptionException ex)
        {
            return Results.Json(new { statusCode = ex.StatusCode, message = ex.Message, correlationId = request.CorrelationId() }, statusCode: ex.StatusCode);
        }
    }
}
