using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionApiEndpoints : IEndpoint
{
    internal const string AuthorizationPolicy = "SubscriptionBilling";

    public void AddRoute(IEndpointRouteBuilder app)
    {
        var billing = app.MapGroup("/api")
            .WithTags("Subscriptions")
            .RequireAuthorization(AuthorizationPolicy)
            .WithMetadata(
                new ProducesResponseTypeMetadata(StatusCodes.Status401Unauthorized, typeof(void)),
                new ProducesResponseTypeMetadata(StatusCodes.Status403Forbidden, typeof(void)),
                new ProducesResponseTypeMetadata(StatusCodes.Status502BadGateway, typeof(ProblemDetails), new[] { "application/problem+json" }),
                new ProducesResponseTypeMetadata(StatusCodes.Status503ServiceUnavailable, typeof(ProblemDetails), new[] { "application/problem+json" }))
            .AddEndpointFilter(HandleBillingErrorsAsync);

        billing.MapGet("/subscription-plans", ListPlansAsync)
            .WithName("ListSubscriptionPlans")
            .Produces<SubscriptionPlansResponse>();

        billing.MapPost("/subscriptions", SubscribeAsync)
            .WithName("SubscribeToPlan")
            .Produces<SubscriptionDetails>(StatusCodes.Status201Created)
            .Produces<SubscriptionDetails>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        billing.MapGet("/my-subscriptions", ListSubscriptionsAsync)
            .WithName("ListMySubscriptions")
            .Produces<MySubscriptionsResponse>();
    }

    private static async Task<IResult> ListPlansAsync(SubscriptionService subscriptions, CancellationToken cancellationToken) =>
        Results.Ok(await subscriptions.ListPlansAsync(cancellationToken));

    private static async Task<IResult> SubscribeAsync(
        SubscribeRequest request, HttpContext context, UserManager<ApplicationUser> users,
        SubscriptionService subscriptions, CancellationToken cancellationToken)
    {
        var user = await users.GetUserAsync(context.User);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["planHandle"] = new[] { "Choose a subscription plan." }
            });
        }

        var result = await subscriptions.SubscribeAsync(user, request.PlanHandle, cancellationToken);
        if (result is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Subscription plan unavailable.");
        }

        var (subscription, created) = result.Value;
        return created
            ? Results.Json(subscription, statusCode: StatusCodes.Status201Created)
            : Results.Ok(subscription);
    }

    private static async Task<IResult> ListSubscriptionsAsync(
        HttpContext context, UserManager<ApplicationUser> users,
        SubscriptionService subscriptions, CancellationToken cancellationToken)
    {
        var user = await users.GetUserAsync(context.User);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        return Results.Ok(await subscriptions.ListSubscriptionsAsync(user, cancellationToken));
    }

    private static async ValueTask<object?> HandleBillingErrorsAsync(
        EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        try
        {
            return await next(context);
        }
        catch (MaxioException exception)
        {
            var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<SubscriptionApiEndpoints>>();
            logger.LogWarning("Billing request {Endpoint} returned {StatusCode} (Maxio HTTP status {ProviderStatus}).",
                context.HttpContext.GetEndpoint()?.DisplayName, exception.StatusCode, exception.ProviderStatus);
            return Results.Problem(statusCode: exception.StatusCode, title: exception.Message);
        }
    }
}
