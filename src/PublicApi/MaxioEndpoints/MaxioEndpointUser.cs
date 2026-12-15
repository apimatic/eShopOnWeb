using System.Threading;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

internal static class MaxioEndpointUser
{
    public static string RequireUserName(IHttpContextAccessor httpContextAccessor)
    {
        var name = httpContextAccessor.HttpContext?.User?.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new MaxioBillingException(401, "The caller is not signed in.");
        }

        return name;
    }

    public static CancellationToken RequestToken(IHttpContextAccessor httpContextAccessor) =>
        httpContextAccessor.HttpContext?.RequestAborted ?? CancellationToken.None;
}
