using System;
using System.Collections.Generic;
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
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        var routes = app.MapGroup("api")
            .WithTags("SubscriptionEndpoints")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .AddEndpointFilter(HandleMaxioErrorsAsync);

        routes.MapGet("subscription-plans", ListPlansAsync)
            .WithName("ListSubscriptionPlans")
            .Produces<SubscriptionPlansResponse>();

        routes.MapPost("subscriptions", SubscribeAsync)
            .WithName("Subscribe")
            .Produces<SubscriptionDetails>(StatusCodes.Status201Created)
            .Produces<SubscriptionDetails>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        routes.MapGet("my-subscriptions", ListMySubscriptionsAsync)
            .WithName("ListMySubscriptions")
            .Produces<MySubscriptionsResponse>();
    }

    private static async Task<IResult> ListPlansAsync(SubscriptionBillingService billing, CancellationToken cancellationToken) =>
        Results.Ok(await billing.ListPlansAsync(cancellationToken));

    private static async Task<IResult> SubscribeAsync(
        SubscribeRequest request, ClaimsPrincipal principal, UserManager<ApplicationUser> users,
        SubscriptionBillingService billing, CancellationToken cancellationToken)
    {
        var planHandle = request.PlanHandle?.Trim();
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["planHandle"] = new[] { "Select a subscription plan." }
            });
        }

        var user = await FindUserAsync(principal, users);
        if (user == null)
        {
            return Results.Unauthorized();
        }

        var (subscription, created, rejection) = await billing.SubscribeAsync(user, planHandle, cancellationToken);
        if (rejection != null)
        {
            return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity, title: rejection);
        }

        if (subscription == null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Subscription plan unavailable.");
        }

        return Results.Json(subscription, statusCode: created ? StatusCodes.Status201Created : StatusCodes.Status200OK);
    }

    private static async Task<IResult> ListMySubscriptionsAsync(
        ClaimsPrincipal principal, UserManager<ApplicationUser> users, SubscriptionBillingService billing,
        CancellationToken cancellationToken)
    {
        var user = await FindUserAsync(principal, users);
        return user == null
            ? Results.Unauthorized()
            : Results.Ok(await billing.ListForUserAsync(user, cancellationToken));
    }

    private static Task<ApplicationUser?> FindUserAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users) =>
        principal.Identity?.Name is { Length: > 0 } name
            ? users.FindByNameAsync(name)
            : Task.FromResult<ApplicationUser?>(null);

    private static async ValueTask<object?> HandleMaxioErrorsAsync(
        EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try
        {
            return await next(context);
        }
        catch (MaxioException ex)
        {
            var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<SubscriptionEndpoints>>();
            logger.LogWarning("Maxio operation {Operation} failed. Upstream status {Status}.", ex.Operation, ex.UpstreamStatus);

            var title = ex.PublicStatus switch
            {
                StatusCodes.Status422UnprocessableEntity => "Maxio could not enroll this account in the selected plan.",
                StatusCodes.Status503ServiceUnavailable => "Subscription billing is temporarily unavailable.",
                _ => "Subscription billing received an unexpected response."
            };
            return Results.Problem(statusCode: ex.PublicStatus, title: title);
        }
    }
}
