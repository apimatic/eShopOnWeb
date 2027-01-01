using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", HandleAsync)
            .RequireAuthorization(SubscriptionAuthentication.Policy)
            .AddEndpointFilter<SubscriptionEndpointFilter>()
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .Produces<SubscriptionDto>(StatusCodes.Status202Accepted)
            .Produces<SubscriptionDto>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .WithTags("Subscriptions");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, HttpContext context,
        UserManager<ApplicationUser> users, SubscriptionService subscriptions)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["planHandle"] = new[] { "A plan handle is required." }
            });
        }

        var user = await users.GetUserAsync(context.User);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity,
                title: "An account email is required to subscribe.");
        }

        var result = await subscriptions.SubscribeAsync(user.Id, user.Email, request.PlanHandle, context.RequestAborted);
        if (result is not { } enrollment)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Subscription plan is unavailable.");
        }

        if (enrollment.Subscription.State == "pending")
        {
            return Results.Json(enrollment.Subscription, statusCode: StatusCodes.Status202Accepted);
        }

        return enrollment.Created
            ? Results.Json(enrollment.Subscription, statusCode: StatusCodes.Status201Created)
            : Results.Ok(enrollment.Subscription);
    }
}

public sealed record SubscribeRequest(string? PlanHandle);
