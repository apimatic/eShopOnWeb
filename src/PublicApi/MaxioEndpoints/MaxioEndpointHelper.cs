using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

public static class MaxioEndpointHelper
{
    /// <summary>The shopper's identity: the name in the JWT.</summary>
    public static string User(ClaimsPrincipal principal) =>
        principal.FindFirst(ClaimTypes.Name)?.Value ?? principal.Identity?.Name
        ?? throw new MaxioException(401, "The token carries no user name.");

    /// <summary>
    /// Runs a billing request within its total time budget and turns a refusal into a 4xx with a reason.
    /// </summary>
    public static async Task<IResult> RunAsync(HttpContext http, Func<CancellationToken, Task<IResult>> body)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        budget.CancelAfter(MaxioGateway.Budget);
        try
        {
            return await body(budget.Token);
        }
        catch (MaxioException ex)
        {
            return Refuse(ex.Status, ex.Message);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            return Refuse(503, "The billing system did not answer within the time allowed.");
        }
    }

    private static IResult Refuse(int status, string reason) =>
        Results.Text(new ErrorDetails { StatusCode = status, Message = reason }.ToString(), "application/json", statusCode: status);
}
