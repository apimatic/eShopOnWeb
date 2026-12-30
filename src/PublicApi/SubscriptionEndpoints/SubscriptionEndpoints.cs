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
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        var shopperPolicy = new AuthorizationPolicyBuilder(JwtBearerDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser()
            .RequireClaim(ClaimTypes.NameIdentifier)
            .Build();
        var group = app.MapGroup("api")
            .RequireAuthorization(shopperPolicy)
            .WithTags("SubscriptionEndpoints");

        group.MapGet("/subscription-plans", ListPlansAsync)
            .WithName("ListSubscriptionPlans")
            .Produces<IReadOnlyList<SubscriptionPlan>>()
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/subscriptions", SubscribeAsync)
            .WithName("Subscribe")
            .Produces<ShopperSubscription>(StatusCodes.Status201Created)
            .Produces<ShopperSubscription>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapGet("/my-subscriptions", ListMySubscriptionsAsync)
            .WithName("ListMySubscriptions")
            .Produces<IReadOnlyList<ShopperSubscription>>()
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
    }

    private static async Task<IResult> ListPlansAsync(BillingSubscriptions billing, CancellationToken cancellationToken) =>
        Results.Ok(await billing.ListPlansAsync(cancellationToken));

    private static async Task<IResult> SubscribeAsync(SubscribeRequest request, ClaimsPrincipal principal,
        UserManager<ApplicationUser> userManager, BillingSubscriptions billing, CancellationToken cancellationToken)
    {
        var planHandle = request.PlanHandle?.Trim();
        if (string.IsNullOrEmpty(planHandle))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["planHandle"] = new[] { "Select a plan." } });
        }

        var user = await userManager.GetUserAsync(principal);
        if (user == null)
        {
            return Results.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity, title: "An account email is required to subscribe.");
        }

        var result = await billing.SubscribeAsync(user.Id, user.Email, planHandle, cancellationToken);
        if (result == null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "That subscription plan is unavailable.");
        }

        var (subscription, created) = result.Value;
        return created
            ? Results.Json(subscription, statusCode: StatusCodes.Status201Created)
            : Results.Ok(subscription);
    }

    private static async Task<IResult> ListMySubscriptionsAsync(ClaimsPrincipal principal, HttpContext context,
        UserManager<ApplicationUser> userManager, BillingSubscriptions billing, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-store";
        var user = await userManager.GetUserAsync(principal);
        return user == null
            ? Results.Unauthorized()
            : Results.Ok(await billing.ListSubscriptionsAsync(user.Id, cancellationToken));
    }
}
