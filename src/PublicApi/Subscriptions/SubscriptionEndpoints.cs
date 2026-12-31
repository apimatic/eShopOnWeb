using System.Collections.Generic;
using System.Net;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        var routes = app.MapGroup("api").WithTags("SubscriptionEndpoints")
            .RequireAuthorization(policy => policy.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser().RequireClaim(ClaimTypes.NameIdentifier))
            .WithMetadata(
                new ProducesResponseTypeMetadata(StatusCodes.Status401Unauthorized),
                new ProducesResponseTypeMetadata(StatusCodes.Status403Forbidden),
                new ProducesResponseTypeMetadata(StatusCodes.Status502BadGateway, typeof(ProblemDetails), new[] { "application/problem+json" }),
                new ProducesResponseTypeMetadata(StatusCodes.Status503ServiceUnavailable, typeof(ProblemDetails), new[] { "application/problem+json" }))
            .AddEndpointFilter(async (context, next) =>
            {
                context.HttpContext.Response.Headers.CacheControl = "no-store";
                try
                {
                    return await next(context);
                }
                catch (MaxioException error)
                {
                    var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<SubscriptionEndpoints>>();
                    logger.LogWarning("Maxio operation {Operation} failed with status {StatusCode}.",
                        error.Operation, error.StatusCode);
                    var status = error.IsConfigurationError || error.StatusCode == HttpStatusCode.TooManyRequests
                        ? StatusCodes.Status503ServiceUnavailable
                        : StatusCodes.Status502BadGateway;
                    return Results.Problem(statusCode: status, title: "Billing is temporarily unavailable.");
                }
            });

        routes.MapGet("/subscription-plans", async (SubscriptionService subscriptions, CancellationToken cancellationToken) =>
                Results.Ok(await subscriptions.ListPlansAsync(cancellationToken)))
            .WithName("ListSubscriptionPlans")
            .Produces<SubscriptionPlansResponse>();

        routes.MapPost("/subscriptions", async (CreateSubscriptionRequest request, HttpContext context,
            UserManager<ApplicationUser> users, SubscriptionService subscriptions, CancellationToken cancellationToken) =>
            {
                if (string.IsNullOrWhiteSpace(request.PlanHandle))
                    return Results.ValidationProblem(new Dictionary<string, string[]>
                    {
                        ["planHandle"] = new[] { "A plan handle is required." }
                    });

                var user = await users.GetUserAsync(context.User);
                return user is null
                    ? Results.Unauthorized()
                    : await subscriptions.SubscribeAsync(user, request.PlanHandle, cancellationToken);
            })
            .WithName("CreateSubscription")
            .Produces<SubscriptionDetails>(StatusCodes.Status201Created)
            .Produces<SubscriptionDetails>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        routes.MapGet("/my-subscriptions", async (HttpContext context, UserManager<ApplicationUser> users,
            SubscriptionService subscriptions, CancellationToken cancellationToken) =>
            {
                var user = await users.GetUserAsync(context.User);
                return user is null
                    ? Results.Unauthorized()
                    : Results.Ok(await subscriptions.ListMySubscriptionsAsync(user.Id, cancellationToken));
            })
            .WithName("ListMySubscriptions")
            .Produces<MySubscriptionsResponse>();
    }
}
