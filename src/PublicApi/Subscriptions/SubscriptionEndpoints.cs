using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal static class SubscriptionEndpointHelpers
{
    /// <summary>The caller's identity comes from the JWT (ClaimTypes.Name = user name), never from the request.</summary>
    public static string? UserId(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name);

    public static IResult Fail(SubscriptionException ex) =>
        Results.Text(new BlazorShared.Models.ErrorDetails { StatusCode = ex.StatusCode, Message = ex.Message }.ToString(),
            "application/json", statusCode: ex.StatusCode);
}

/// <summary>Lists the plans offered in the configured Maxio product family</summary>
public class SubscriptionPlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (SubscriptionService service, CancellationToken ct) => await HandleAsync(service, ct))
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionService service, CancellationToken ct)
    {
        var response = new ListSubscriptionPlansResponse(Guid.NewGuid());
        try
        {
            var listing = await service.ListPlansAsync(ct);
            response.Plans = listing.Plans;
            response.IsComplete = listing.IsComplete;
            return Results.Ok(response);
        }
        catch (SubscriptionException ex) { return SubscriptionEndpointHelpers.Fail(ex); }
    }
}

/// <summary>Subscribes the authenticated user to a plan</summary>
public class CreateSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateSubscriptionRequestBody request, ClaimsPrincipal user, SubscriptionService service, CancellationToken ct) =>
                await HandleAsync(request, user, service, ct))
            .Produces<SubscriptionResponse>(StatusCodes.Status201Created)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequestBody request, ClaimsPrincipal user, SubscriptionService service, CancellationToken ct)
    {
        var userId = SubscriptionEndpointHelpers.UserId(user);
        if (string.IsNullOrWhiteSpace(userId)) return Results.Unauthorized();

        var response = new SubscriptionResponse(request.CorrelationId());
        try
        {
            response.Subscription = await service.SubscribeAsync(userId, request.PlanHandle, ct);
            return Results.Created("api/my-subscriptions", response);
        }
        catch (SubscriptionException ex) { return SubscriptionEndpointHelpers.Fail(ex); }
    }
}

/// <summary>Lists the authenticated user's subscriptions</summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ClaimsPrincipal user, SubscriptionService service, CancellationToken ct) => await HandleAsync(user, service, ct))
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ClaimsPrincipal user, SubscriptionService service, CancellationToken ct)
    {
        var userId = SubscriptionEndpointHelpers.UserId(user);
        if (string.IsNullOrWhiteSpace(userId)) return Results.Unauthorized();

        var response = new MySubscriptionsResponse(Guid.NewGuid());
        try
        {
            response.Subscriptions = await service.ListMineAsync(userId, ct);
            return Results.Ok(response);
        }
        catch (SubscriptionException ex) { return SubscriptionEndpointHelpers.Fail(ex); }
    }
}
