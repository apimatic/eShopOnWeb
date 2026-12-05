using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

internal static class BillingEndpointSupport
{
    /// <summary>The caller's identity comes only from the JWT.</summary>
    public static string Username(ClaimsPrincipal user)
    {
        var name = user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
            throw new BillingException(401, "The token carries no user name.");
        return name;
    }

    /// <summary>Runs the handler under one deadline shared by every Maxio call of the request.</summary>
    public static async Task<IResult> Run<T>(HttpContext http, Func<CancellationToken, Task<T>> handler, int successStatus = 200)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        cts.CancelAfter(MaxioBillingService.RequestBudget);
        try
        {
            var result = await handler(cts.Token);
            return successStatus == 201 ? Results.Json(result, statusCode: 201) : Results.Ok(result);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            throw new BillingException(504, "The billing system did not answer in time.");
        }
    }
}
