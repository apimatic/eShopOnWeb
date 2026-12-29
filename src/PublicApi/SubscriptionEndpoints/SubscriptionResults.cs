using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>One place that turns a failed subscription operation into a caller-safe HTTP result.</summary>
public static class SubscriptionResults
{
    public static async Task<IResult> RunAsync(Func<Task<IResult>> work)
    {
        try
        {
            return await work();
        }
        catch (SubscriptionFailureException ex)
        {
            return Results.Json(
                new SubscriptionError { StatusCode = ex.StatusCode, Message = ex.Message, Details = ex.Details },
                statusCode: ex.StatusCode);
        }
    }

    public static IResult Outcome(SubscriptionResponse response, SubscriptionOutcome outcome)
    {
        response.Subscription = outcome.Subscription;
        response.Existing = outcome.Existing;
        return Results.Ok(response);
    }
}
