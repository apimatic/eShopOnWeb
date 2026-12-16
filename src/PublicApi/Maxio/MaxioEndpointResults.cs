using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioEndpointResults
{
    public static string RequireUsername(ClaimsPrincipal user)
    {
        var username = user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(username))
        {
            throw new MaxioOperationException(401, "A signed-in shopper is required.");
        }

        return username;
    }

    public static async Task<IResult> ExecuteAsync(
        CancellationToken requestAborted,
        Func<CancellationToken, Task<IResult>> action)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(30));

        try
        {
            return await action(budget.Token);
        }
        catch (MaxioOperationException ex)
        {
            return Results.Problem(
                statusCode: ex.StatusCode,
                title: "Maxio request failed",
                detail: ex.Message);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            return Results.Problem(
                statusCode: 504,
                title: "Maxio request timed out",
                detail: "The Maxio request did not complete within 30 seconds.");
        }
    }
}
