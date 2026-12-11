using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public record SubscribeRequest(string? PlanHandle, string? FirstName, string? LastName);

internal static class SubscriptionHttp
{
    public static IResult Problem(SubscriptionException ex) =>
        Results.Json(new { statusCode = (int)ex.Status, message = ex.Message, outcomeUnknown = ex.OutcomeUnknown }, statusCode: (int)ex.Status);

    // Identity comes from the JWT: IdentityTokenClaimService puts the username in ClaimTypes.Name.
    public static string? UserName(ClaimsPrincipal user) => user.FindFirst(ClaimTypes.Name)?.Value;
}

/// <summary>Lists the plans available for subscription.</summary>
public class SubscriptionPlanListEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ISubscriptionService service, CancellationToken ct) =>
            {
                try { return Results.Ok(await service.ListPlansAsync(ct)); }
                catch (SubscriptionException ex) { return SubscriptionHttp.Problem(ex); }
            })
            .Produces<PlanList>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Subscribes the calling user to a plan.</summary>
public class CreateSubscriptionEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
            {
                try
                {
                    var result = await service.SubscribeAsync(SubscriptionHttp.UserName(user) ?? string.Empty,
                        request.PlanHandle ?? string.Empty, request.FirstName, request.LastName, ct);
                    return result.Created
                        ? Results.Created("api/my-subscriptions", result.Subscription)
                        : Results.Ok(result.Subscription);
                }
                catch (SubscriptionException ex) { return SubscriptionHttp.Problem(ex); }
            })
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }
}

/// <summary>Lists the calling user's subscriptions.</summary>
public class MySubscriptionsEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
            {
                try { return Results.Ok(await service.ListMySubscriptionsAsync(SubscriptionHttp.UserName(user) ?? string.Empty, ct)); }
                catch (SubscriptionException ex) { return SubscriptionHttp.Problem(ex); }
            })
            .Produces<MySubscriptionsResult>()
            .WithTags("SubscriptionEndpoints");
    }
}
