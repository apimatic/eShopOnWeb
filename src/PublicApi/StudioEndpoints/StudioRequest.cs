using System;
using System.Threading;
using Microsoft.eShopWeb.PublicApi.Studio;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Base of the studio requests: the caller's identity (from the JWT) and the request's time budget.</summary>
public abstract class StudioRequest : BaseRequest
{
    public string UserName { get; init; } = string.Empty;
    public CancellationToken Ct { get; init; }

    /// <summary>The caller waits at most this long in total, whatever happens upstream.</summary>
    public static CancellationTokenSource Budget(CancellationToken aborted)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        cts.CancelAfter(StudioServiceCollectionExtensions.RequestBudget);
        return cts;
    }

    public static string RequireUser(System.Security.Claims.ClaimsPrincipal user) =>
        string.IsNullOrWhiteSpace(user.Identity?.Name)
            ? throw new StudioException(401, "The token does not identify a user.")
            : user.Identity!.Name!;
}
