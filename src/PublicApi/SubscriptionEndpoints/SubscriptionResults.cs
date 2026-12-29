using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class SubscriptionResults
{
    /// <summary>Runs a handler and turns a translated failure into the HTTP answer; nothing from the SDK reaches the wire.</summary>
    public static async Task<IResult> Run(Func<Task<IResult>> handler)
    {
        try
        {
            return await handler();
        }
        catch (SubscriptionFailure f)
        {
            return Results.Json(new ErrorBody { StatusCode = f.StatusCode, Message = f.Message }, statusCode: f.StatusCode);
        }
    }
}
