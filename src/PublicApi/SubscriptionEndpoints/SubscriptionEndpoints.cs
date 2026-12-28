using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>GET /api/subscription-plans - the plans the configured product family offers.</summary>
public class ListSubscriptionPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, SubscriptionEndpointHelper h) =>
            {
                var id = Guid.NewGuid();
                return h.Run(http, id, "list-plans", async (svc, _) =>
                {
                    var plans = await svc.ListPlansAsync(http.RequestAborted);
                    return new ListSubscriptionPlansResponse(id) { Plans = plans.Plans, Truncated = plans.Truncated };
                }, needsCaller: false);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>POST /api/subscriptions - subscribe the caller to a plan (idempotent).</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (SubscribeRequest request, HttpContext http, SubscriptionEndpointHelper h) =>
            {
                var id = request.CorrelationId();
                if (string.IsNullOrWhiteSpace(request.PlanHandle))
                    return Task.FromResult(SubscriptionEndpointHelper.Error(400, "planHandle is required.", id));
                var plan = request.PlanHandle.Trim();
                return h.Run(http, id, "subscribe", async (svc, caller) =>
                    new SubscriptionResponse(id, await svc.SubscribeAsync(caller!, plan, http.RequestAborted)));
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>GET /api/my-subscriptions - the caller's own subscriptions.</summary>
public class ListMySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, SubscriptionEndpointHelper h) =>
            {
                var id = Guid.NewGuid();
                return h.Run(http, id, "my-subscriptions", async (svc, caller) =>
                {
                    var list = await svc.ListMySubscriptionsAsync(caller!, http.RequestAborted);
                    return new ListMySubscriptionsResponse(id) { Subscriptions = list.Subscriptions, Truncated = list.Truncated };
                });
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>POST /api/subscriptions/{subscriptionId}/switch - move one of the caller's subscriptions to another plan.</summary>
public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, SwitchSubscriptionRequest request, HttpContext http, SubscriptionEndpointHelper h) =>
            {
                var id = request.CorrelationId();
                if (string.IsNullOrWhiteSpace(request.PlanHandle))
                    return Task.FromResult(SubscriptionEndpointHelper.Error(400, "planHandle is required.", id));
                var plan = request.PlanHandle.Trim();
                return h.Run(http, id, "switch", async (svc, caller) =>
                    new SubscriptionResponse(id, await svc.SwitchAsync(caller!, subscriptionId, plan, http.RequestAborted)));
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>POST /api/subscriptions/{subscriptionId}/cancel - cancel one of the caller's subscriptions.</summary>
public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, HttpContext http, SubscriptionEndpointHelper h) =>
            {
                var id = Guid.NewGuid();
                return h.Run(http, id, "cancel", async (svc, caller) =>
                    new SubscriptionResponse(id, await svc.CancelAsync(caller!, subscriptionId, http.RequestAborted)));
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }
}
