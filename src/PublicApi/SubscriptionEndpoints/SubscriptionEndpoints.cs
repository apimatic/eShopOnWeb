using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public record SubscribeRequest(string? PlanHandle);
public record SwitchPlanRequest(string? PlanHandle);

/// <summary>Subscription billing endpoints (Maxio is the system of record). JWT-authenticated; identity comes from the token.</summary>
public class SubscriptionEndpoints : IEndpoint
{
    private const string Tag = "SubscriptionEndpoints";

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (SubscriptionService service, HttpContext http) =>
                Results.Ok(await service.ListPlansAsync(http.RequestAborted)))
            .Produces<PlanCatalog>().WithTags(Tag);

        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (SubscriptionService service, UserManager<ApplicationUser> users, ClaimsPrincipal principal, HttpContext http) =>
            {
                var shopper = await ResolveAsync(users, principal);
                return shopper is null ? Results.Unauthorized() : Results.Ok(await service.ListMineAsync(shopper, http.RequestAborted));
            })
            .Produces<SubscriptionList>().WithTags(Tag);

        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (SubscribeRequest request, SubscriptionService service, UserManager<ApplicationUser> users, ClaimsPrincipal principal) =>
            {
                var shopper = await ResolveAsync(users, principal);
                return shopper is null ? Results.Unauthorized() : Results.Ok(await service.SubscribeAsync(shopper, request.PlanHandle, CancellationToken.None));
            })
            .Produces<SubscriptionDto>().WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, SwitchPlanRequest request, SubscriptionService service, UserManager<ApplicationUser> users, ClaimsPrincipal principal) =>
            {
                var shopper = await ResolveAsync(users, principal);
                return shopper is null ? Results.Unauthorized() : Results.Ok(await service.SwitchAsync(shopper, subscriptionId, request.PlanHandle, CancellationToken.None));
            })
            .Produces<SubscriptionDto>().WithTags(Tag);

        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, SubscriptionService service, UserManager<ApplicationUser> users, ClaimsPrincipal principal) =>
            {
                var shopper = await ResolveAsync(users, principal);
                return shopper is null ? Results.Unauthorized() : Results.Ok(await service.CancelAsync(shopper, subscriptionId, CancellationToken.None));
            })
            .Produces<SubscriptionDto>().WithTags(Tag);
    }

    /// <summary>The token carries only the user name; the stable id and email come from the identity store.</summary>
    private static async Task<Shopper?> ResolveAsync(UserManager<ApplicationUser> users, ClaimsPrincipal principal)
    {
        var name = principal.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(name)) return null;
        var user = await users.FindByNameAsync(name);
        if (user is null) return null;
        return new Shopper(user.Id, user.UserName ?? name, user.Email ?? name);
    }
}
