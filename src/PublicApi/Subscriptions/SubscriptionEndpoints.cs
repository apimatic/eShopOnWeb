using System;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public abstract class SubscriptionEndpoint
{
    protected static async Task<IResult> Execute(HttpContext context, Func<Task<IResult>> action)
    {
        context.Response.Headers.CacheControl = "no-store";
        try { return await action(); }
        catch (ShopperNotFoundException) { return Results.Unauthorized(); }
        catch (InvalidPlanException) { return Results.BadRequest(new { message = "Choose an available subscription plan." }); }
        catch (SignupPendingException) { return Results.Conflict(new { message = "Your signup is being reconciled. Check your subscriptions before trying again." }); }
        catch (MaxioException) { return Results.Problem("The billing service could not complete the request. Check your subscriptions before trying again.", statusCode: 502); }
    }
}

public sealed class PlansEndpoint : SubscriptionEndpoint, IEndpoint<IResult, HttpContext, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/subscription-plans", HandleAsync).RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme }).Produces<Plan[]>().WithTags("Subscriptions");
    public Task<IResult> HandleAsync(HttpContext context, SubscriptionService service)
        => Execute(context, async () => Results.Ok(await service.Plans(context.RequestAborted)));
}

public sealed class MySubscriptionsEndpoint : SubscriptionEndpoint, IEndpoint<IResult, HttpContext, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/my-subscriptions", HandleAsync).RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme }).Produces<Subscription[]>().WithTags("Subscriptions");
    public Task<IResult> HandleAsync(HttpContext context, SubscriptionService service)
        => Execute(context, async () => Results.Ok(await service.Mine(context.User, context.RequestAborted)));
}

public sealed class SubscribeEndpoint : SubscriptionEndpoint, IEndpoint<IResult, HttpContext, SubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapPost("api/subscriptions", HandleAsync).RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme }).Accepts<SubscribeRequest>("application/json").Produces<Subscription>().WithTags("Subscriptions");
    public Task<IResult> HandleAsync(HttpContext context, SubscriptionService service)
        => Execute(context, async () =>
        {
            if (!context.Request.HasJsonContentType()) return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
            SubscribeRequest? request;
            try { request = await context.Request.ReadFromJsonAsync<SubscribeRequest>(cancellationToken: context.RequestAborted); }
            catch (JsonException) { return Results.BadRequest(new { message = "Invalid request body." }); }
            return Results.Ok(await service.Subscribe(context.User, request?.PlanHandle, context.RequestAborted));
        });
}
