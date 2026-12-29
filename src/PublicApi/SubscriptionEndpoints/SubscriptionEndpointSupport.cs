using System;
using System.Net;
using System.Security.Claims;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Shared boundary for the subscription endpoints: identity and one failure-to-status mapping.</summary>
internal static class SubscriptionEndpointSupport
{
    public static string? UserName(ClaimsPrincipal user) =>
        string.IsNullOrWhiteSpace(user.Identity?.Name) ? null : user.Identity!.Name;

    public static IResult Error(int status, string message) =>
        Results.Content(new ErrorDetails { StatusCode = status, Message = message }.ToString(), "application/json", statusCode: status);

    public static async Task<IResult> RunAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (SubscriptionException ex)
        {
            return Error(ex.StatusCode, ex.Message);
        }
    }
}
