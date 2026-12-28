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

/// <summary>Lists the caller's own subscriptions</summary>
public class ListMySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] (
                ClaimsPrincipal principal, UserManager<ApplicationUser> users,
                ISubscriptionService service, CancellationToken ct) =>
                SubscriptionEndpointSupport.RunAsync(async () =>
                {
                    var user = await SubscriptionEndpointSupport.ResolveUserAsync(principal, users);
                    if (user is null) return Results.Unauthorized();
                    return Results.Ok(new ListMySubscriptionsResponse(Guid.NewGuid())
                    {
                        Subscriptions = await service.ListMySubscriptionsAsync(user, ct),
                    });
                }))
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}
