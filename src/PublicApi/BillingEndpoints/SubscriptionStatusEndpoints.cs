using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Pause, resume, cancel and restart one of the signed-in shopper's subscriptions
/// </summary>
public class SubscriptionStatusEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        Map(app, "pause", (b, buyer, id, ct) => b.Pause(buyer, id, ct));
        Map(app, "resume", (b, buyer, id, ct) => b.Resume(buyer, id, ct));
        Map(app, "cancel", (b, buyer, id, ct) => b.Cancel(buyer, id, ct));
        Map(app, "restart", (b, buyer, id, ct) => b.Restart(buyer, id, ct));
    }

    private static void Map(IEndpointRouteBuilder app, string action,
        Func<BillingService, string, int, CancellationToken, Task<SubscriptionDto>> run)
    {
        app.MapPost($"api/subscriptions/{{subscriptionId}}/{action}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (ClaimsPrincipal user, int subscriptionId, BillingService billing, CancellationToken ct) =>
            {
                var dto = await run(billing, BuyerId.From(user), subscriptionId, ct);
                return Results.Ok(new SubscriptionDetailResponse { Subscription = dto });
            })
            .Produces<SubscriptionDetailResponse>()
            .WithTags("BillingEndpoints");
    }
}
