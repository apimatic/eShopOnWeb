using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Shared by every billing endpoint: the caller's identity comes from the JWT, the whole Maxio conversation
/// runs under one deadline, and a request the app cannot carry out answers with a 4xx and a reason.
/// </summary>
public static class BillingEndpointSupport
{
    public const string SCHEME = JwtBearerDefaults.AuthenticationScheme;

    public static string Username(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name
        ?? throw new MaxioException(401, "The token carries no user name.");

    public static async Task<IResult> RunAsync<T>(Func<CancellationToken, Task<T>> body, CancellationToken requestAborted, int successStatus = 200)
    {
        try
        {
            var result = await MaxioGateway.BoundedAsync(body, requestAborted);
            return Results.Json(result, statusCode: successStatus);
        }
        catch (MaxioException ex)
        {
            return Refuse(ex.StatusCode, ex.Message);
        }
    }

    public static IResult Refuse(int status, string message) => Results.Json(new { statusCode = status, message }, statusCode: status);
}
