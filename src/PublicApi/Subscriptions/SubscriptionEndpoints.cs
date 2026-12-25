using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscribeRequest(string? PlanHandle);

internal static class SubscriptionEndpoints
{
    public static void MapSubscriptionEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api").WithTags("Subscriptions")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme });
        group.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            try
            {
                return await next(context);
            }
            catch (MaxioNotConfiguredException)
            {
                return Results.Problem(statusCode: 503, title: "Subscription billing is not configured.");
            }
            catch (MaxioException)
            {
                return Results.Problem(statusCode: 502, title: "The billing provider did not return a usable response.");
            }
        });

        group.MapGet("/subscription-plans", async (HttpContext context, SubscriptionService service) =>
                Results.Ok(await service.ListPlansAsync(context.RequestAborted)))
            .WithName("ListSubscriptionPlans")
            .Produces<IReadOnlyList<SubscriptionPlan>>()
            .Produces(401).ProducesProblem(502).ProducesProblem(503);

        group.MapPost("/subscriptions", async (SubscribeRequest request, HttpContext context,
            UserManager<ApplicationUser> users, SubscriptionService service) =>
        {
            var user = await users.GetUserAsync(context.User);
            if (user is null) return Results.Unauthorized();
            var handle = request.PlanHandle?.Trim();
            if (string.IsNullOrEmpty(handle))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["planHandle"] = ["A plan handle is required."] });

            var result = await service.SubscribeAsync(user, handle, context.RequestAborted);
            return result.Status switch
            {
                SignupStatus.Created => Results.Json(result.Subscription, statusCode: StatusCodes.Status201Created),
                SignupStatus.Existing => Results.Ok(result.Subscription),
                SignupStatus.PlanNotFound => Results.Problem(statusCode: 404, title: "This plan is not available for signup."),
                SignupStatus.EmailRequired => Results.Problem(statusCode: 422, title: "Your account must have an email address to subscribe."),
                SignupStatus.Rejected => Results.Problem(statusCode: 422, title: "The billing provider rejected the signup."),
                SignupStatus.Unconfirmed => Results.Problem(statusCode: 409, title: "The signup outcome is not yet confirmed.",
                    detail: "Check My Subscriptions or retry to look up the outcome. Retrying will not submit another signup."),
                _ => throw new InvalidOperationException("Unknown subscription signup result.")
            };
        })
            .WithName("Subscribe")
            .Produces<ShopperSubscription>().Produces<ShopperSubscription>(201)
            .ProducesValidationProblem().Produces(401).ProducesProblem(404).ProducesProblem(409)
            .ProducesProblem(422).ProducesProblem(502).ProducesProblem(503);

        group.MapGet("/my-subscriptions", async (HttpContext context, UserManager<ApplicationUser> users,
            SubscriptionService service) =>
        {
            var user = await users.GetUserAsync(context.User);
            return user is null ? Results.Unauthorized() : Results.Ok(await service.ListSubscriptionsAsync(user, context.RequestAborted));
        })
            .WithName("ListMySubscriptions")
            .Produces<IReadOnlyList<ShopperSubscription>>()
            .Produces(401).ProducesProblem(502).ProducesProblem(503);
    }
}
