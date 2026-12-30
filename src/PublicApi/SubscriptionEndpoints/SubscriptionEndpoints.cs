using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class PlanRequestBody
{
    public string? PlanHandle { get; set; }
}

public class SubscriptionPlansEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ISubscriptionService service, CancellationToken ct) => await HandleAsync(service, ct))
            .Produces<SubscriptionPlansResult>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ISubscriptionService service, CancellationToken ct) =>
        Results.Ok(await service.ListPlansAsync(ct));
}

public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ClaimsPrincipal user, ISubscriptionService service, ICallerResolver resolver, CancellationToken ct) =>
                await HandleAsync(user, service, resolver, ct))
            .Produces<IReadOnlyList<SubscriptionDto>>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal user, ISubscriptionService service,
        ICallerResolver resolver, CancellationToken ct)
    {
        var caller = await resolver.ResolveAsync(user);
        return Results.Ok(await service.ListMineAsync(caller, ct));
    }
}

public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (PlanRequestBody body, ClaimsPrincipal user, ISubscriptionService service, ICallerResolver resolver) =>
                await HandleAsync(body, user, service, resolver))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(PlanRequestBody body, ClaimsPrincipal user,
        ISubscriptionService service, ICallerResolver resolver)
    {
        var caller = await resolver.ResolveAsync(user);
        return Results.Ok(await service.SubscribeAsync(caller, body.PlanHandle ?? ""));
    }
}

public class SwitchSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, PlanRequestBody body, ClaimsPrincipal user, ISubscriptionService service, ICallerResolver resolver) =>
                await HandleAsync(subscriptionId, body, user, service, resolver))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, PlanRequestBody body, ClaimsPrincipal user,
        ISubscriptionService service, ICallerResolver resolver)
    {
        var caller = await resolver.ResolveAsync(user);
        return Results.Ok(await service.SwitchAsync(caller, subscriptionId, body.PlanHandle ?? ""));
    }
}

public class CancelSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId:int}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (int subscriptionId, ClaimsPrincipal user, ISubscriptionService service, ICallerResolver resolver) =>
                await HandleAsync(subscriptionId, user, service, resolver))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(int subscriptionId, ClaimsPrincipal user,
        ISubscriptionService service, ICallerResolver resolver)
    {
        var caller = await resolver.ResolveAsync(user);
        return Results.Ok(await service.CancelAsync(caller, subscriptionId));
    }
}
