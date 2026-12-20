using System;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal static class SubscriptionEndpointSupport
{
    public const string AuthenticationScheme = JwtBearerDefaults.AuthenticationScheme;
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(20);

    /// <summary>
    /// A single total deadline for every SDK call in a request. options.Timeout only
    /// bounds one attempt; this token is the caller's whole-call budget.
    /// </summary>
    public static CancellationTokenSource Deadline(HttpContext? httpContext)
    {
        var cts = httpContext is null
            ? new CancellationTokenSource()
            : CancellationTokenSource.CreateLinkedTokenSource(httpContext.RequestAborted);
        cts.CancelAfter(RequestBudget);
        return cts;
    }

    public static string? UserId(HttpContext? httpContext) => httpContext?.User?.Identity?.Name;
}
