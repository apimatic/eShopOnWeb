using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class CallerIdentity
{
    /// <summary>The caller comes from the JWT (the tokens issued by this API carry the user name as ClaimTypes.Name).</summary>
    public static string? UserName(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.Name) ?? user.Identity?.Name;
}

/// <summary>Lists the plans the configured Maxio product family offers.</summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, ListPlansRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, HttpContext http) =>
            {
                return await HandleAsync(new ListPlansRequest(), service, http.RequestAborted);
            })
            .Produces<ListPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(ListPlansRequest request, ISubscriptionService service) =>
        HandleAsync(request, service, default);

    public async Task<IResult> HandleAsync(ListPlansRequest request, ISubscriptionService service, System.Threading.CancellationToken ct)
    {
        var catalog = await service.GetPlansAsync(ct);
        return Results.Ok(new ListPlansResponse(request.CorrelationId()) { Plans = catalog.Plans, IsComplete = catalog.IsComplete });
    }
}

/// <summary>Subscribes the caller to a plan (idempotent per caller + plan).</summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlanSelectionBody? body, ClaimsPrincipal user, ISubscriptionService service, HttpContext http) =>
            {
                var userName = CallerIdentity.UserName(user);
                if (string.IsNullOrWhiteSpace(userName)) return Results.Unauthorized();
                return await HandleAsync(new SubscribeRequest { UserName = userName, PlanHandle = body?.Resolve() }, service, http.RequestAborted);
            })
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionService service) =>
        HandleAsync(request, service, default);

    public async Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionService service, System.Threading.CancellationToken ct) =>
        Results.Ok(await service.SubscribeAsync(request.UserName, request.PlanHandle, ct));
}

/// <summary>Lists the caller's own subscriptions.</summary>
public class MySubscriptionsEndpoint : IEndpoint<IResult, MySubscriptionsRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriptionService service, HttpContext http) =>
            {
                var userName = CallerIdentity.UserName(user);
                if (string.IsNullOrWhiteSpace(userName)) return Results.Unauthorized();
                return await HandleAsync(new MySubscriptionsRequest { UserName = userName }, service, http.RequestAborted);
            })
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(MySubscriptionsRequest request, ISubscriptionService service) =>
        HandleAsync(request, service, default);

    public async Task<IResult> HandleAsync(MySubscriptionsRequest request, ISubscriptionService service, System.Threading.CancellationToken ct) =>
        Results.Ok(new MySubscriptionsResponse(request.CorrelationId())
        {
            Subscriptions = await service.GetSubscriptionsAsync(request.UserName, ct)
        });
}

/// <summary>Moves one of the caller's subscriptions to another plan.</summary>
public class SwitchSubscriptionEndpoint : IEndpoint<IResult, SwitchSubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, PlanSelectionBody? body, ClaimsPrincipal user, ISubscriptionService service, HttpContext http) =>
            {
                var userName = CallerIdentity.UserName(user);
                if (string.IsNullOrWhiteSpace(userName)) return Results.Unauthorized();
                return await HandleAsync(new SwitchSubscriptionRequest
                {
                    UserName = userName,
                    SubscriptionId = subscriptionId,
                    PlanHandle = body?.Resolve()
                }, service, http.RequestAborted);
            })
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SwitchSubscriptionRequest request, ISubscriptionService service) =>
        HandleAsync(request, service, default);

    public async Task<IResult> HandleAsync(SwitchSubscriptionRequest request, ISubscriptionService service, System.Threading.CancellationToken ct) =>
        Results.Ok(await service.SwitchPlanAsync(request.UserName, request.SubscriptionId, request.PlanHandle, ct));
}

/// <summary>Cancels one of the caller's subscriptions.</summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, CancelSubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (int subscriptionId, ClaimsPrincipal user, ISubscriptionService service, HttpContext http) =>
            {
                var userName = CallerIdentity.UserName(user);
                if (string.IsNullOrWhiteSpace(userName)) return Results.Unauthorized();
                return await HandleAsync(new CancelSubscriptionRequest { UserName = userName, SubscriptionId = subscriptionId }, service, http.RequestAborted);
            })
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(CancelSubscriptionRequest request, ISubscriptionService service) =>
        HandleAsync(request, service, default);

    public async Task<IResult> HandleAsync(CancelSubscriptionRequest request, ISubscriptionService service, System.Threading.CancellationToken ct) =>
        Results.Ok(await service.CancelAsync(request.UserName, request.SubscriptionId, ct));
}
