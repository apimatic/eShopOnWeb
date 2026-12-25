using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscribeRequest(string? ProductHandle);

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, HttpContext, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/subscription-plans", HandleAsync)
        .Produces<SubscriptionPlan[]>()
        .Produces(StatusCodes.Status401Unauthorized)
        .Produces(StatusCodes.Status502BadGateway)
        .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
        .WithTags("Subscriptions");

    public Task<IResult> HandleAsync(HttpContext context, SubscriptionService service) =>
        service.GetPlansAsync(context.RequestAborted);
}

public sealed class SubscribeEndpoint : IEndpoint<IResult, HttpContext, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapPost("api/subscriptions", HandleAsync)
        .Accepts<SubscribeRequest>("application/json")
        .Produces<SubscriptionView>()
        .Produces(StatusCodes.Status202Accepted)
        .Produces(StatusCodes.Status400BadRequest)
        .Produces(StatusCodes.Status401Unauthorized)
        .Produces(StatusCodes.Status404NotFound)
        .Produces(StatusCodes.Status415UnsupportedMediaType)
        .Produces(StatusCodes.Status502BadGateway)
        .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
        .WithTags("Subscriptions");

    public async Task<IResult> HandleAsync(HttpContext context, SubscriptionService service)
    {
        SubscribeRequest? request;
        try { request = await context.Request.ReadFromJsonAsync<SubscribeRequest>(cancellationToken: context.RequestAborted); }
        catch (System.Text.Json.JsonException) { return Results.BadRequest(new { error = "Invalid JSON request." }); }
        catch (System.InvalidOperationException) { return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType); }
        if (request is null) return Results.BadRequest(new { error = "A subscription request is required." });
        return await service.SubscribeAsync(context.User, request, context.RequestAborted);
    }
}

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, HttpContext, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/my-subscriptions", HandleAsync)
        .Produces<SubscriptionView[]>()
        .Produces(StatusCodes.Status401Unauthorized)
        .Produces(StatusCodes.Status502BadGateway)
        .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
        .WithTags("Subscriptions");

    public Task<IResult> HandleAsync(HttpContext context, SubscriptionService service) =>
        service.GetMySubscriptionsAsync(context.User, context.RequestAborted);
}
