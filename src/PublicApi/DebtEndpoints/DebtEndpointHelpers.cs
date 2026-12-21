using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.DebtEndpoints.Spinwheel;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

internal static class DebtEndpointHelpers
{
    /// <summary>The eShop user's identity, taken from the JWT name claim (how the rest of eShop reads identity).</summary>
    public static string? GetUserName(HttpContext http) => http.User?.Identity?.Name;

    /// <summary>A 4xx/5xx ProblemDetails carrying the caller-safe reason from a <see cref="DebtManagerException"/>.</summary>
    public static IResult Problem(DebtManagerException ex) =>
        Results.Problem(detail: ex.Message, statusCode: ex.StatusCode);

    /// <summary>A 401 when the request carried no usable identity (should not happen behind [Authorize]).</summary>
    public static IResult Unauthorized() =>
        Results.Problem(detail: "The request is not authenticated.", statusCode: 401);
}
