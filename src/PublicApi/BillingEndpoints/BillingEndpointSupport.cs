using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

internal static class BillingEndpointSupport
{
    public const string SHOPPER_TAG = "SubscriptionEndpoints";
    public const string ADMIN_TAG = "BillingAdminEndpoints";

    /// <summary>The caller identity comes from the JWT (the Identity user name).</summary>
    public static string? UserName(ClaimsPrincipal principal) => principal.Identity?.Name;

    /// <summary>Runs a handler; every refusal the app cannot carry out answers a 4xx (or 5xx) with a reason.</summary>
    public static async Task<IResult> RunAsync(ClaimsPrincipal principal, bool needsUser, Func<string, Task<IResult>> handler)
    {
        var user = UserName(principal);
        if (needsUser && string.IsNullOrWhiteSpace(user))
            return Fail(401, "The token carries no user identity.");
        try
        {
            return await handler(user ?? string.Empty);
        }
        catch (BillingException ex)
        {
            return Fail(ex.Status, ex.Message);
        }
    }

    public static IResult Fail(int status, string message) =>
        Results.Json(new { status, error = message }, statusCode: status);
}
