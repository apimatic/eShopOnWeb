using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointHelpers
{
    public static IResult Fail(SubscriptionException ex) =>
        Results.Json(new BlazorShared.Models.ErrorDetails { StatusCode = ex.Status, Message = ex.Message }, statusCode: ex.Status);
}

/// <summary>Lists the plans the configured product family offers.</summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (ISubscriptionService service, CancellationToken ct) =>
                await HandleAsync(service, ct))
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(ISubscriptionService service) => HandleAsync(service, CancellationToken.None);

    public async Task<IResult> HandleAsync(ISubscriptionService service, CancellationToken ct)
    {
        try
        {
            var (plans, truncated) = await service.ListPlansAsync(ct);
            return Results.Ok(new ListSubscriptionPlansResponse { Plans = plans, Truncated = truncated });
        }
        catch (SubscriptionException ex) { return SubscriptionEndpointHelpers.Fail(ex); }
    }
}

/// <summary>Subscribes the authenticated user to a plan (idempotent per user and plan).</summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (CreateSubscriptionRequest? request, ClaimsPrincipal user, ISubscriptionService service) =>
            {
                var name = user.FindFirstValue(ClaimTypes.Name);
                if (string.IsNullOrWhiteSpace(name)) return Results.Unauthorized();
                try
                {
                    request ??= new CreateSubscriptionRequest();
                    var sub = await service.SubscribeAsync(name, request.PlanHandle);
                    return Results.Ok(new SubscribeResponse(request.CorrelationId()) { Subscription = sub });
                }
                catch (SubscriptionException ex) { return SubscriptionEndpointHelpers.Fail(ex); }
            })
            .Produces<SubscribeResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    // Identity comes from the token, so the interface method is not used by the route.
    public Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionService service) =>
        Task.FromResult(Results.Unauthorized());
}

/// <summary>Lists the authenticated user's subscriptions.</summary>
public class ListMySubscriptionsEndpoint : IEndpoint<IResult, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
            {
                var name = user.FindFirstValue(ClaimTypes.Name);
                if (string.IsNullOrWhiteSpace(name)) return Results.Unauthorized();
                try
                {
                    var (items, truncated) = await service.ListMineAsync(name, ct);
                    return Results.Ok(new ListMySubscriptionsResponse { Subscriptions = items, Truncated = truncated });
                }
                catch (SubscriptionException ex) { return SubscriptionEndpointHelpers.Fail(ex); }
            })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(ISubscriptionService service) => Task.FromResult(Results.Unauthorized());
}
