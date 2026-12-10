using System;
using System.Net;
using System.Security.Claims;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>Runs a billing handler; identity comes from the JWT and every refusal answers with its own 4xx/5xx and reason.</summary>
public static class BillingEndpointHelper
{
    public static async Task<IResult> RunAsync(HttpContext http, Func<string, Task<IResult>> handler)
    {
        var user = http.User.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(user)) return Error(401, "The token carries no user name.");
        try
        {
            return await handler(user);
        }
        catch (BillingException ex)
        {
            return Error(ex.StatusCode, ex.Message);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            return Error((int)HttpStatusCode.GatewayTimeout, "The request took too long.");
        }
    }

    private static IResult Error(int status, string message) =>
        Results.Json(new ErrorDetails { StatusCode = status, Message = message }, statusCode: status);
}
