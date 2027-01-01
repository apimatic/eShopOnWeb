using System.Collections.Generic;
using System.Globalization;
using System.Net;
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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        var routes = app.MapGroup("api")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .WithTags("SubscriptionEndpoints")
            .AddEndpointFilter(HandleBillingErrorsAsync);

        routes.MapGet("subscription-plans", ListPlansAsync)
            .Produces<SubscriptionPlansResponse>();
        routes.MapPost("subscriptions", SubscribeAsync)
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .Produces<SubscribeResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        routes.MapGet("my-subscriptions", ListMySubscriptionsAsync)
            .Produces<MySubscriptionsResponse>();
    }

    private static async Task<IResult> ListPlansAsync(SubscriptionService subscriptions, CancellationToken cancellationToken) =>
        Results.Ok(new SubscriptionPlansResponse(await subscriptions.ListPlansAsync(cancellationToken)));

    private static async Task<IResult> SubscribeAsync(SubscribeRequest request, ClaimsPrincipal principal,
        UserManager<ApplicationUser> users, SubscriptionService subscriptions, CancellationToken cancellationToken)
    {
        var user = await users.GetUserAsync(principal);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.Problem("A plan handle is required.", statusCode: StatusCodes.Status400BadRequest);
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return Results.Problem("The account needs an email address to subscribe.",
                statusCode: StatusCodes.Status422UnprocessableEntity);
        }

        var result = await subscriptions.SubscribeAsync(user, request.PlanHandle, cancellationToken);
        if (result is null)
        {
            return Results.Problem("The selected plan is unavailable.", statusCode: StatusCodes.Status404NotFound);
        }

        var response = new SubscribeResponse(result.Subscription);
        return result.Created ? Results.Json(response, statusCode: StatusCodes.Status201Created) : Results.Ok(response);
    }

    private static async Task<IResult> ListMySubscriptionsAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users,
        SubscriptionService subscriptions, CancellationToken cancellationToken)
    {
        var user = await users.GetUserAsync(principal);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var result = await subscriptions.ListForUserAsync(user.Id, cancellationToken);
        return Results.Ok(new MySubscriptionsResponse(result));
    }

    private static async ValueTask<object?> HandleBillingErrorsAsync(EndpointFilterInvocationContext invocation,
        EndpointFilterDelegate next)
    {
        var context = invocation.HttpContext;
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            return await next(invocation);
        }
        catch (MaxioException error)
        {
            var logger = context.RequestServices.GetRequiredService<ILogger<SubscriptionEndpoints>>();
            logger.LogWarning("Billing request failed with Maxio status {StatusCode}.", (int)error.Status);
            if (error.RetryAfter is { } retryAfter)
            {
                context.Response.Headers.RetryAfter = retryAfter.ToString("R", CultureInfo.InvariantCulture);
            }

            return error.Status switch
            {
                HttpStatusCode.UnprocessableEntity => Results.Problem("Maxio rejected the signup.",
                    statusCode: StatusCodes.Status422UnprocessableEntity),
                HttpStatusCode.GatewayTimeout => Results.Problem("Billing did not respond in time.",
                    statusCode: StatusCodes.Status504GatewayTimeout),
                HttpStatusCode.Conflict or HttpStatusCode.ServiceUnavailable or HttpStatusCode.TooManyRequests =>
                    Results.Problem("Billing is temporarily unavailable. Retry the same request.",
                        statusCode: StatusCodes.Status503ServiceUnavailable),
                _ => Results.Problem("Billing could not complete the request.",
                    statusCode: StatusCodes.Status502BadGateway)
            };
        }
    }
}

internal sealed record SubscribeRequest(string? PlanHandle);
internal sealed record SubscriptionPlansResponse(IReadOnlyList<SubscriptionPlan> Plans);
internal sealed record SubscribeResponse(SubscriptionDetails Subscription);
internal sealed record MySubscriptionsResponse(IReadOnlyList<SubscriptionDetails> Subscriptions);
