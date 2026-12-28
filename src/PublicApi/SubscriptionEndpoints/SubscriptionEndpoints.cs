using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>GET /api/subscription-plans</summary>
public class SubscriptionPlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, CancellationToken ct) =>
            {
                var response = new ListSubscriptionPlansResponse(new PlanHandleRequest().CorrelationId());
                var plans = await service.GetPlansAsync(ct);
                response.Plans = plans.Plans;
                response.Truncated = plans.Truncated;
                return Results.Ok(response);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>POST /api/subscriptions</summary>
public class CreateSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlanHandleRequest request, ClaimsPrincipal user, ISubscriptionService service, UserManager<ApplicationUser> users) =>
            {
                var shopper = await ShopperResolver.ResolveAsync(user, users);
                if (shopper is null) return Results.Unauthorized();
                var subscription = await service.SubscribeAsync(shopper, request.PlanHandle?.Trim() ?? string.Empty);
                return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = subscription });
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>GET /api/my-subscriptions</summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
            {
                var shopper = await ShopperResolver.ResolveAsync(user);
                if (shopper is null) return Results.Unauthorized();
                var subs = await service.GetMySubscriptionsAsync(shopper, ct);
                return Results.Ok(new ListMySubscriptionsResponse(new PlanHandleRequest().CorrelationId()) { Subscriptions = subs });
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>POST /api/subscriptions/{subscriptionId}/switch</summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, PlanHandleRequest request, ClaimsPrincipal user, ISubscriptionService service) =>
            {
                var shopper = await ShopperResolver.ResolveAsync(user);
                if (shopper is null) return Results.Unauthorized();
                var subscription = await service.SwitchPlanAsync(shopper, subscriptionId, request.PlanHandle?.Trim() ?? string.Empty);
                return Results.Ok(new SubscriptionResponse(request.CorrelationId()) { Subscription = subscription });
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>POST /api/subscriptions/{subscriptionId}/cancel</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, ISubscriptionService service) =>
            {
                var shopper = await ShopperResolver.ResolveAsync(user);
                if (shopper is null) return Results.Unauthorized();
                var subscription = await service.CancelAsync(shopper, subscriptionId);
                return Results.Ok(new SubscriptionResponse(new PlanHandleRequest().CorrelationId()) { Subscription = subscription });
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}
