using System;
using System.Security.Claims;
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
/// Subscribes the signed-in shopper to a plan (no card details)
/// </summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlanHandleRequest request, ClaimsPrincipal principal, BillingService billing, HttpContext http) =>
            {
                var user = principal.Identity?.Name ?? throw new BillingException(401, "The token carries no user name.");
                var sub = await BillingService.Bounded(ct => billing.SubscribeAsync(user, request.PlanHandle, ct), http.RequestAborted, 90);
                return Results.Created($"api/subscriptions/{sub.Id}", sub);
            })
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}
