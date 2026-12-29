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
using MinimalApi.Endpoint;
using static Microsoft.eShopWeb.PublicApi.Subscriptions.SubscriptionEndpointSupport;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Lists the plans offered in the configured Maxio product family</summary>
public class SubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionPlansRequest, SubscriptionService, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscriptionService service, CancellationToken ct) =>
                await HandleAsync(new SubscriptionPlansRequest(), service, ct))
            .Produces<PlanListDto>().WithTags(Tag);
    }

    public Task<IResult> HandleAsync(SubscriptionPlansRequest request, SubscriptionService service, CancellationToken ct) =>
        Execute(async () => Results.Ok(await service.ListPlansAsync(ct)));
}

/// <summary>Lists the caller's subscriptions</summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, MySubscriptionsRequest, SubscriptionService, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, SubscriptionService service, CancellationToken ct) =>
                await HandleAsync(new MySubscriptionsRequest { UserName = UserName(user) }, service, ct))
            .Produces<SubscriptionDto[]>().WithTags(Tag);
    }

    public Task<IResult> HandleAsync(MySubscriptionsRequest request, SubscriptionService service, CancellationToken ct) =>
        Execute(async () => request.UserName is null
            ? Results.Unauthorized()
            : Results.Ok(await service.ListMineAsync(request.UserName, ct)));
}

/// <summary>Subscribes the caller to a plan (idempotent)</summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, SubscriptionService, UserManager<ApplicationUser>>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeBody? body, ClaimsPrincipal user, SubscriptionService service, UserManager<ApplicationUser> users) =>
                await HandleAsync(new SubscribeRequest { UserName = UserName(user), PlanHandle = body?.PlanHandle }, service, users))
            .Produces<SubscriptionDto>().WithTags(Tag);
    }

    public Task<IResult> HandleAsync(SubscribeRequest request, SubscriptionService service, UserManager<ApplicationUser> users) =>
        Execute(async () =>
        {
            if (request.UserName is null) return Results.Unauthorized();
            var email = (await users.FindByNameAsync(request.UserName))?.Email;
            return Results.Ok(await service.SubscribeAsync(request.UserName, email, request.PlanHandle));
        });
}

/// <summary>Moves one of the caller's subscriptions to another plan</summary>
public class SwitchSubscriptionEndpoint : IEndpoint<IResult, SwitchSubscriptionRequest, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, SubscribeBody? body, ClaimsPrincipal user, SubscriptionService service) =>
                await HandleAsync(new SwitchSubscriptionRequest { UserName = UserName(user), SubscriptionId = subscriptionId, PlanHandle = body?.PlanHandle }, service))
            .Produces<SubscriptionDto>().WithTags(Tag);
    }

    public Task<IResult> HandleAsync(SwitchSubscriptionRequest request, SubscriptionService service) =>
        Execute(async () => request.UserName is null
            ? Results.Unauthorized()
            : Results.Ok(await service.SwitchAsync(request.UserName, request.SubscriptionId, request.PlanHandle)));
}

/// <summary>Cancels one of the caller's subscriptions</summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, CancelSubscriptionApiRequest, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, SubscriptionService service) =>
                await HandleAsync(new CancelSubscriptionApiRequest { UserName = UserName(user), SubscriptionId = subscriptionId }, service))
            .Produces<SubscriptionDto>().WithTags(Tag);
    }

    public Task<IResult> HandleAsync(CancelSubscriptionApiRequest request, SubscriptionService service) =>
        Execute(async () => request.UserName is null
            ? Results.Unauthorized()
            : Results.Ok(await service.CancelAsync(request.UserName, request.SubscriptionId)));
}
