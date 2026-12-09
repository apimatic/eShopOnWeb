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

/// <summary>Subscribes the signed-in shopper to a plan (no card details).</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingResults.Scheme)] async (SubscribeRequest request, ClaimsPrincipal principal, BillingService billing, CancellationToken ct) =>
                await BillingResults.Run(async () =>
                {
                    var refused = principal.Unauthenticated(out var user);
                    if (refused != null) return refused;
                    var sub = await billing.SubscribeAsync(user, request?.PlanHandle, ct);
                    return Results.Created($"api/subscriptions/{sub.Id}", sub);
                }))
           .WithTags("BillingEndpoints");
    }
}
