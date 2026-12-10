using System.Threading;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi;

internal static class EndpointIdentity
{
    public static string? GetBuyerId(IHttpContextAccessor accessor) =>
        accessor.HttpContext?.User.Identity?.Name;

    public static CancellationToken GetCancellationToken(IHttpContextAccessor accessor) =>
        accessor.HttpContext?.RequestAborted ?? CancellationToken.None;
}
