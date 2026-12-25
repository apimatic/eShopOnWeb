using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal static class SubscriptionEndpoints
{
    public static void MapSubscriptionEndpoints(this IEndpointRouteBuilder app)
    {
        var routes = app.MapGroup("/api").WithTags("Subscriptions")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme });

        routes.MapGet("/subscription-plans", (HttpContext context, UserManager<ApplicationUser> users,
            SubscriptionService billing, ILogger<SubscriptionService> logger) => RunAsync(context, users, logger,
                async _ => Results.Ok(await billing.ListPlansAsync(context.RequestAborted))))
            .WithName("ListSubscriptionPlans")
            .Produces<IReadOnlyList<SubscriptionPlan>>();

        routes.MapPost("/subscriptions", (SubscribeRequest request, HttpContext context, UserManager<ApplicationUser> users,
            SubscriptionService billing, ILogger<SubscriptionService> logger) => RunAsync(context, users, logger, async user =>
            {
                var handle = request.PlanHandle;
                if (string.IsNullOrWhiteSpace(handle) || handle.Length > 255 || handle.Any(char.IsControl))
                    return Results.Problem(title: "A valid planHandle is required.", statusCode: 400);

                var result = await billing.SubscribeAsync(user, handle, context.RequestAborted);
                return result.Created ? Results.Created("/api/my-subscriptions", result.Subscription) : Results.Ok(result.Subscription);
            }))
            .WithName("CreateSubscription")
            .Produces<SubscriptionDetails>(StatusCodes.Status201Created)
            .Produces<SubscriptionDetails>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);

        routes.MapGet("/my-subscriptions", (HttpContext context, UserManager<ApplicationUser> users,
            SubscriptionService billing, ILogger<SubscriptionService> logger) => RunAsync(context, users, logger,
                async user => Results.Ok(await billing.ListMineAsync(user, context.RequestAborted))))
            .WithName("ListMySubscriptions")
            .Produces<IReadOnlyList<SubscriptionDetails>>();
    }

    private static async Task<IResult> RunAsync(HttpContext context, UserManager<ApplicationUser> users,
        ILogger logger, Func<ApplicationUser, Task<IResult>> action)
    {
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var user = await users.GetUserAsync(context.User);
            return user is null ? Results.Unauthorized() : await action(user);
        }
        catch (Exception ex) when (ex is DbException or DbUpdateException)
        {
            logger.LogError("Storage error while processing a subscription request: {ErrorType}", ex.GetType().Name);
            return Results.Problem(title: "Subscription billing is temporarily unavailable.", statusCode: 503);
        }
        catch (SubscriptionRequestException ex)
        {
            return Results.Problem(title: ex.Message, statusCode: ex.Status);
        }
        catch (MaxioException ex)
        {
            // Don't expose or log provider response bodies, request URLs or shopper details.
            logger.LogWarning("Maxio operation {Operation} failed: {Failure} ({StatusCode})",
                ex.Operation, ex.Failure, ex.StatusCode);
            return ex switch
            {
                { Failure: MaxioFailure.Configuration } => Results.Problem(title: "Subscription billing is not configured.", statusCode: 503),
                { Failure: MaxioFailure.Timeout } => Results.Problem(title: "The billing provider did not respond in time.", statusCode: 504),
                { StatusCode: HttpStatusCode.TooManyRequests } => Results.Problem(title: "Subscription billing is temporarily busy.", statusCode: 503),
                { Operation: "createSubscription" or "createCustomer", StatusCode: HttpStatusCode.UnprocessableEntity } =>
                    Results.Problem(title: "The billing provider could not accept this enrollment.", statusCode: 422),
                _ => Results.Problem(title: "Could not complete the billing request.", statusCode: 502)
            };
        }
    }
}
