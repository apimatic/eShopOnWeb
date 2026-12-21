using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class SubscriptionEndpointSupport
{
    public static async Task<(SubscriptionUser? User, IResult? Error)> ResolveUserAsync(
        HttpContext context, UserManager<ApplicationUser> userManager)
    {
        var user = await SubscriptionIdentity.ResolveAsync(context.User, userManager);
        return user is null
            ? (null, Results.Json(new { error = "A valid bearer token with a user identity is required." }, statusCode: 401))
            : (user, null);
    }

    public static CancellationTokenSource CreateBudget(HttpContext context)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        cts.CancelAfter(SubscriptionService.RequestBudget);
        return cts;
    }

    public static IDisposable LogScope(ILogger logger, Guid correlationId) =>
        logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = correlationId })!;

    public static IResult Failure(MaxioGatewayException ex) => ex.Kind switch
    {
        MaxioFailureKind.InvalidRequest => Results.BadRequest(new { error = ex.Message }),
        MaxioFailureKind.NotFound => Results.NotFound(new { error = ex.Message }),
        MaxioFailureKind.Conflict => Results.Json(new { error = ex.Message }, statusCode: 409),
        MaxioFailureKind.Unavailable => Results.Json(new { error = ex.Message }, statusCode: 502),
        _ => Results.Json(new { error = "Billing request failed." }, statusCode: 500)
    };
}
