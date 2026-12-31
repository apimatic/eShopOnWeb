using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlansEndpoint : IEndpoint<IResult, ISubscriptionBilling, CancellationToken>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", HandleAsync)
            .Produces<ListPlansResponse>()
            .AsSubscriptionEndpoint();
    }

    public async Task<IResult> HandleAsync(ISubscriptionBilling billing, CancellationToken cancellationToken)
    {
        var plans = await billing.ListPlansAsync(cancellationToken);
        return Results.Ok(new ListPlansResponse { Plans = plans });
    }
}

public class MySubscriptionsEndpoint : IEndpoint<IResult, HttpContext, UserManager<ApplicationUser>, ISubscriptionBilling>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions", HandleAsync)
            .Produces<ListSubscriptionsResponse>()
            .AsSubscriptionEndpoint();
    }

    public async Task<IResult> HandleAsync(HttpContext context, UserManager<ApplicationUser> users,
        ISubscriptionBilling billing)
    {
        var user = await users.GetUserAsync(context.User);
        if (user == null)
            return Results.Unauthorized();

        var subscriptions = await billing.ListSubscriptionsAsync(user.Id, context.RequestAborted);
        return Results.Ok(new ListSubscriptionsResponse { Subscriptions = subscriptions });
    }
}

public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", HandleAsync)
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .Produces<SubscribeResponse>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .AsSubscriptionEndpoint();
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, HttpContext context,
        UserManager<ApplicationUser> users, ISubscriptionBilling billing)
    {
        var user = await users.GetUserAsync(context.User);
        if (user == null)
            return Results.Unauthorized();
        if (string.IsNullOrWhiteSpace(user.Email))
            return Results.Problem("A billing email is required.", statusCode: StatusCodes.Status422UnprocessableEntity);

        var handle = request.ProductHandle?.Trim();
        if (string.IsNullOrEmpty(handle))
            return InvalidPlan();

        var enrollment = await billing.SubscribeAsync(user.Id, user.Email, handle, context.RequestAborted);
        if (enrollment == null)
            return InvalidPlan();

        var response = new SubscribeResponse(request.CorrelationId()) { Subscription = enrollment.Subscription };
        return enrollment.Created ? Results.Created("/api/my-subscriptions", response) : Results.Ok(response);
    }

    private static IResult InvalidPlan() => Results.ValidationProblem(new Dictionary<string, string[]>
    {
        ["productHandle"] = new[] { "Select an available product handle from /api/subscription-plans." }
    });
}

internal static class SubscriptionRoutes
{
    internal static void AsSubscriptionEndpoint(this RouteHandlerBuilder route)
    {
        route.RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .WithTags("SubscriptionEndpoints")
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout)
            .AddEndpointFilter(async (context, next) =>
            {
                context.HttpContext.Response.Headers.CacheControl = "no-store";
                try
                {
                    return await next(context);
                }
                catch (MaxioException ex)
                {
                    var (status, detail) = ex.Failure switch
                    {
                        MaxioFailure.Rejected => (422, "The billing provider could not accept this enrollment."),
                        MaxioFailure.Unavailable => (503, "Subscription billing is temporarily unavailable."),
                        MaxioFailure.Timeout => (504, "The billing provider timed out. Check your subscriptions before retrying."),
                        _ => (502, "The billing provider returned an unexpected response.")
                    };
                    return Results.Problem(detail, statusCode: status);
                }
            });
    }
}
