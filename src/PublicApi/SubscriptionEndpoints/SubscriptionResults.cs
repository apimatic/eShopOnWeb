using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionResults
{
    /// <summary>One mapping from subscription failures to HTTP, shared by every subscription endpoint.</summary>
    public static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (SubscriptionException ex)
        {
            return Results.Problem(detail: ex.Message, statusCode: ex.StatusCode, title: ex.Failure.ToString());
        }
    }
}
