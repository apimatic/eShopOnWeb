using System;
using System.Collections.Generic;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public record SubscribeRequest(string ProductHandle);

internal static class SubscriptionEndpointHelpers
{
    public static async Task<ApplicationUser?> CurrentUserAsync(HttpContext context)
    {
        var name = context.User.Identity?.Name;
        return name == null ? null : await context.RequestServices.GetRequiredService<UserManager<ApplicationUser>>().FindByNameAsync(name);
    }

    public static async Task<IResult> ExecuteAsync(HttpContext context, Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { throw; }
        catch (MaxioException ex)
        {
            context.RequestServices.GetRequiredService<ILogger<SubscriptionService>>().LogWarning("Maxio request failed with status {Status}", ex.StatusCode);
            if (ex.StatusCode == HttpStatusCode.UnprocessableEntity)
                return Results.UnprocessableEntity(new { error = "The billing service rejected the request. Contact support before retrying." });
            return Results.Json(new { error = "The billing service could not complete the request. Retry or contact support." }, statusCode: 502);
        }
        catch (Exception ex)
        {
            context.RequestServices.GetRequiredService<ILogger<SubscriptionService>>().LogError("Subscription request failed with {ExceptionType}", ex.GetType().Name);
            return Results.Json(new { error = "The subscription request could not be completed." }, statusCode: 500);
        }
    }
}

public class SubscriptionPlansEndpoint : IEndpoint<IResult, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/subscription-plans", (Delegate)((HttpContext context) => HandleAsync(context)))
        .RequireAuthorization().Produces<IReadOnlyList<SubscriptionPlan>>().WithTags("Subscriptions");

    public Task<IResult> HandleAsync(HttpContext context) => SubscriptionEndpointHelpers.ExecuteAsync(context, async () =>
        Results.Ok(await context.RequestServices.GetRequiredService<SubscriptionService>().PlansAsync(context.RequestAborted)));
}

public class MySubscriptionsEndpoint : IEndpoint<IResult, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapGet("api/my-subscriptions", (Delegate)((HttpContext context) => HandleAsync(context)))
        .RequireAuthorization().Produces<IReadOnlyList<SubscriptionView>>().WithTags("Subscriptions");

    public Task<IResult> HandleAsync(HttpContext context) => SubscriptionEndpointHelpers.ExecuteAsync(context, async () =>
    {
        var user = await SubscriptionEndpointHelpers.CurrentUserAsync(context);
        if (user == null) return Results.Unauthorized();
        return Results.Ok(await context.RequestServices.GetRequiredService<SubscriptionService>().MineAsync(user, context.RequestAborted));
    });
}

public class CreateSubscriptionEndpoint : IEndpoint<IResult, SubscribeRequest, HttpContext>
{
    public void AddRoute(IEndpointRouteBuilder app) => app.MapPost("api/subscriptions", (SubscribeRequest request, HttpContext context) => HandleAsync(request, context))
        .RequireAuthorization().Produces<SubscriptionView>().Produces(StatusCodes.Status202Accepted).WithTags("Subscriptions");

    public Task<IResult> HandleAsync(SubscribeRequest request, HttpContext context) => SubscriptionEndpointHelpers.ExecuteAsync(context, async () =>
    {
        var user = await SubscriptionEndpointHelpers.CurrentUserAsync(context);
        if (user == null) return Results.Unauthorized();
        if (string.IsNullOrWhiteSpace(user.Email)) return Results.BadRequest(new { error = "The account must have an email address." });
        if (string.IsNullOrWhiteSpace(request.ProductHandle) || request.ProductHandle.Length > 200 || request.ProductHandle != request.ProductHandle.Trim())
            return Results.BadRequest(new { error = "A valid productHandle is required." });
        var (subscription, invalidPlan) = await context.RequestServices.GetRequiredService<SubscriptionService>().SubscribeAsync(user, request.ProductHandle, context.RequestAborted);
        if (invalidPlan) return Results.BadRequest(new { error = "The plan is not available in the configured product family." });
        if (subscription == null) return Results.Accepted(value: new { message = "The subscription request is being reconciled. Retry later." });
        return Results.Ok(subscription);
    });
}
