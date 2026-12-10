using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.MaxioEndpoints;

/// <summary>Lists the plans a shopper can subscribe to.</summary>
public class PlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (HttpContext http, MaxioGateway gateway) => MaxioEndpointHelpers.RunAsync(http, async _ =>
            {
                var (plans, truncated) = await gateway.ListPlansAsync();
                return Results.Ok(new { plans, truncated });
            }))
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Subscribes the signed-in shopper to a plan, without card details.</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (SubscribeRequest request, HttpContext http, MaxioGateway gateway) => MaxioEndpointHelpers.RunAsync(http, async name =>
            {
                var sub = await gateway.SubscribeAsync(name, request.PlanHandle);
                return Results.Created($"api/subscriptions/{sub.Id}", sub);
            }))
            .Produces<SubscriptionDto>(201)
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Shows one of the shopper's subscriptions, including whether anything is owed.</summary>
public class GetSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, HttpContext http, MaxioGateway gateway) => MaxioEndpointHelpers.RunAsync(http, async name =>
                Results.Ok(await gateway.GetSubscriptionAsync(name, subscriptionId))))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Pause, resume, cancel and restart a subscription.</summary>
public class SubscriptionStateEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        Map(app, "pause", (g, n, id) => g.PauseAsync(n, id));
        Map(app, "resume", (g, n, id) => g.ResumeAsync(n, id));
        Map(app, "cancel", (g, n, id) => g.CancelAsync(n, id));
        Map(app, "restart", (g, n, id) => g.RestartAsync(n, id));
    }

    private static void Map(IEndpointRouteBuilder app, string verb, Func<MaxioGateway, string, int, Task<SubscriptionDto>> action)
    {
        app.MapPost($"api/subscriptions/{{subscriptionId:int}}/{verb}",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, HttpContext http, MaxioGateway gateway) => MaxioEndpointHelpers.RunAsync(http, async name =>
                Results.Ok(await action(gateway, name, subscriptionId))))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

public class SwitchPlanRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}

/// <summary>Moves a subscription (cancelled ones included) to another plan.</summary>
public class SwitchPlanEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, SwitchPlanRequest request, HttpContext http, MaxioGateway gateway) => MaxioEndpointHelpers.RunAsync(http, async name =>
                Results.Ok(await gateway.SwitchAsync(name, subscriptionId, request.PlanHandle))))
            .Produces<SubscriptionDto>()
            .WithTags("BillingEndpoints");
    }
}

/// <summary>Metered usage for one day.</summary>
public class SubscriptionUsageEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscriptions/{subscriptionId:int}/usage",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            (int subscriptionId, string? date, HttpContext http, MaxioGateway gateway) => MaxioEndpointHelpers.RunAsync(http, async name =>
                Results.Ok(await gateway.GetUsageAsync(name, subscriptionId, date))))
            .Produces<UsageDto>()
            .WithTags("BillingEndpoints");
    }
}
