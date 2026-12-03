using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Studio;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public static class StudioEndpointHelper
{
    /// <summary>The caller's eShop identity, from the JWT. Never taken from the request body.</summary>
    public static string BuyerId(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name
        ?? throw new StudioException(401, "The token does not say who you are.");

    /// <summary>
    /// Runs one request inside the total time budget, linked to the caller going away. A budget that runs out
    /// answers 504 instead of hanging the app, which is the signal for it to try again.
    /// </summary>
    public static async Task<IResult> RunAsync(CancellationToken requestAborted, Func<CancellationToken, Task<IResult>> work)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        budget.CancelAfter(StudioBudget.Total);
        try
        {
            return await work(budget.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            throw new StudioException(504, "The studio system did not answer in time; please try again.", outcomeUnknown: true);
        }
    }
}
