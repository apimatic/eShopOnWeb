using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointHelper
{
    /// <summary>Runs an endpoint body and answers a SubscriptionException with its own status and a caller-safe body.</summary>
    public static async Task<IResult> RunAsync(ILogger logger, Func<Task<IResult>> body)
    {
        try
        {
            return await body();
        }
        catch (SubscriptionException ex)
        {
            return Results.Json(new ErrorBody(ex.Status, ex.Message, ex.OutcomeUnknown), statusCode: ex.Status);
        }
    }
}
