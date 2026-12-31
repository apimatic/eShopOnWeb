using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class SubscriptionEndpoints : IEndpoint
{
    public const string AuthenticationScheme = "SubscriptionBearer";

    public void AddRoute(IEndpointRouteBuilder app)
    {
        var routes = app.MapGroup("api")
            .WithTags("SubscriptionEndpoints")
            .WithMetadata(
                new ProducesResponseTypeMetadata(StatusCodes.Status502BadGateway, typeof(ProblemDetails), new[] { "application/problem+json" }),
                new ProducesResponseTypeMetadata(StatusCodes.Status503ServiceUnavailable, typeof(ProblemDetails), new[] { "application/problem+json" }))
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = AuthenticationScheme })
            .AddEndpointFilter(MaxioProblemsAsync);

        routes.MapGet("subscription-plans", ListPlansAsync)
            .Produces<IReadOnlyList<SubscriptionPlan>>();
        routes.MapPost("subscriptions", SubscribeAsync)
            .Produces<ShopperSubscription>(StatusCodes.Status201Created)
            .Produces<ShopperSubscription>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        routes.MapGet("my-subscriptions", ListSubscriptionsAsync)
            .Produces<IReadOnlyList<ShopperSubscription>>();
    }

    private static async Task<IResult> ListPlansAsync(SubscriptionService subscriptions, CancellationToken cancellationToken)
        => Results.Ok(await subscriptions.ListPlansAsync(cancellationToken));

    private static async Task<IResult> ListSubscriptionsAsync(HttpContext context, UserManager<ApplicationUser> users,
        SubscriptionService subscriptions, CancellationToken cancellationToken)
    {
        var user = await users.GetUserAsync(context.User);
        return user is null
            ? Results.Unauthorized()
            : Results.Ok(await subscriptions.ListSubscriptionsAsync(user.Id, cancellationToken));
    }

    private static async Task<IResult> SubscribeAsync(SubscribeRequest request, HttpContext context,
        UserManager<ApplicationUser> users, SubscriptionService subscriptions, CancellationToken cancellationToken)
    {
        var user = await users.GetUserAsync(context.User);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "A plan handle is required.");
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity,
                title: "Your account needs an email address before you can subscribe.");
        }

        var enrollment = await subscriptions.SubscribeAsync(user, request.PlanHandle, cancellationToken);
        if (enrollment.Pending)
        {
            context.Response.Headers.RetryAfter = "2";
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Enrollment is awaiting confirmation.",
                detail: "Check your subscriptions or retry to look up the enrollment in Maxio.");
        }

        if (enrollment.Subscription is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "This plan is unavailable.");
        }

        return enrollment.Created
            ? Results.Json(enrollment.Subscription, statusCode: StatusCodes.Status201Created)
            : Results.Ok(enrollment.Subscription);
    }

    private static async ValueTask<object?> MaxioProblemsAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        try
        {
            return await next(context);
        }
        catch (MaxioFailure failure)
        {
            if (failure.ConfigurationMissing || failure.Status == HttpStatusCode.TooManyRequests)
            {
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "Subscription billing is temporarily unavailable.");
            }

            if (failure.Status == HttpStatusCode.UnprocessableEntity)
            {
                return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity,
                    title: "Maxio could not enroll this account in the selected plan.");
            }

            return Results.Problem(statusCode: StatusCodes.Status502BadGateway,
                title: "The subscription billing provider could not complete the request.");
        }
    }
}
