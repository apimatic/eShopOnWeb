using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionEndpoints : IEndpoint
{
    public const string ShopperPolicy = "SubscriptionShopper";

    public void AddRoute(IEndpointRouteBuilder app)
    {
        var routes = app.MapGroup("api")
            .RequireAuthorization(ShopperPolicy)
            .WithTags("Subscriptions");

        routes.MapGet("subscription-plans", async (SubscriptionBilling billing, CancellationToken cancellationToken) =>
            Results.Ok(new SubscriptionPlansResponse(await billing.GetPlansAsync(cancellationToken))))
            .Produces<SubscriptionPlansResponse>();

        routes.MapPost("subscriptions", SubscribeAsync)
            .Produces<ShopperSubscription>(StatusCodes.Status201Created)
            .Produces<ShopperSubscription>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        routes.MapGet("my-subscriptions", GetMineAsync)
            .Produces<MySubscriptionsResponse>();
    }

    private static async Task<IResult> SubscribeAsync(SubscribeRequest request, ClaimsPrincipal principal,
        UserManager<ApplicationUser> users, SubscriptionBilling billing, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "A plan handle is required.");
        }

        var user = await users.GetUserAsync(principal);
        if (user is null)
        {
            return Results.Forbid(authenticationSchemes: [JwtBearerDefaults.AuthenticationScheme]);
        }

        var enrollment = await billing.SubscribeAsync(user, request.PlanHandle, cancellationToken);
        if (enrollment is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "This plan is unavailable.");
        }

        var (subscription, created) = enrollment.Value;
        return Results.Json(subscription, statusCode: created ? StatusCodes.Status201Created : StatusCodes.Status200OK);
    }

    private static async Task<IResult> GetMineAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users,
        SubscriptionBilling billing, CancellationToken cancellationToken)
    {
        var user = await users.GetUserAsync(principal);
        if (user is null)
        {
            return Results.Forbid(authenticationSchemes: [JwtBearerDefaults.AuthenticationScheme]);
        }

        return Results.Ok(new MySubscriptionsResponse(await billing.GetMySubscriptionsAsync(user.Id, cancellationToken)));
    }
}
