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

/// <summary>
/// Lists the subscription plans on offer
/// </summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service) => await HandleAsync(service))
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ISubscriptionService service)
    {
        var plans = await service.ListPlansAsync(CancellationToken.None);
        var response = new ListSubscriptionPlansResponse { Truncated = plans.Truncated };
        response.Plans.AddRange(plans.Plans);
        return Results.Ok(response);
    }
}

/// <summary>
/// Subscribes the authenticated user to a plan (idempotent)
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionService, ClaimsPrincipal>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ISubscriptionService service, ClaimsPrincipal user) =>
                await HandleAsync(request, service, user))
            .Produces<CreateSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionService service, ClaimsPrincipal user)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
            throw new SubscriptionException(StatusCodes.Status400BadRequest, "planHandle is required.");

        var userName = user.Identity?.Name
            ?? throw new SubscriptionException(StatusCodes.Status401Unauthorized, "Unauthenticated.");

        var subscription = await service.SubscribeAsync(userName, request.PlanHandle, CancellationToken.None);
        return Results.Ok(new CreateSubscriptionResponse(request.CorrelationId()) { Subscription = subscription });
    }
}

/// <summary>
/// Lists the authenticated user's subscriptions
/// </summary>
public class ListMySubscriptionsEndpoint : IEndpoint<IResult, ISubscriptionService, ClaimsPrincipal>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, ClaimsPrincipal user, CancellationToken ct) =>
                await HandleAsync(service, user, ct))
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(ISubscriptionService service, ClaimsPrincipal user)
        => HandleAsync(service, user, CancellationToken.None);

    public async Task<IResult> HandleAsync(ISubscriptionService service, ClaimsPrincipal user, CancellationToken ct)
    {
        var userName = user.Identity?.Name
            ?? throw new SubscriptionException(StatusCodes.Status401Unauthorized, "Unauthenticated.");
        var response = new ListMySubscriptionsResponse();
        response.Subscriptions.AddRange(await service.ListMySubscriptionsAsync(userName, ct));
        return Results.Ok(response);
    }
}
