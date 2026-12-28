using System;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Subscribes the caller to a plan (idempotent: repeating returns the subscription already held)</summary>
public class CreateSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (
                PlanHandleRequest request, ClaimsPrincipal principal, UserManager<ApplicationUser> users,
                ISubscriptionService service, CancellationToken ct) =>
                SubscriptionEndpointSupport.RunAsync(async () =>
                {
                    var user = await SubscriptionEndpointSupport.ResolveUserAsync(principal, users);
                    if (user is null) return Results.Unauthorized();
                    var subscription = await service.SubscribeAsync(user, request.PlanHandle ?? string.Empty, ct);
                    return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = subscription });
                }))
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}
