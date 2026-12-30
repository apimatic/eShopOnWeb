using System.Collections.Generic;
using System.Net;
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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        var routes = app.MapGroup("/api")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .WithTags("Subscriptions")
            .AddEndpointFilter(HandleBillingErrorsAsync);

        routes.MapGet("/subscription-plans", ListPlansAsync)
            .Produces<SubscriptionPlansResponse>();
        routes.MapPost("/subscriptions", SubscribeAsync)
            .Produces<SubscriptionDetails>(StatusCodes.Status201Created)
            .Produces<SubscriptionDetails>(StatusCodes.Status202Accepted)
            .Produces<SubscriptionDetails>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity);
        routes.MapGet("/my-subscriptions", ListSubscriptionsAsync)
            .Produces<MySubscriptionsResponse>();
    }

    private static async Task<IResult> ListPlansAsync(SubscriptionService subscriptions, CancellationToken cancellationToken) =>
        Results.Ok(new SubscriptionPlansResponse(await subscriptions.ListPlansAsync(cancellationToken)));

    private static async Task<IResult> SubscribeAsync(SubscribeRequest request, ClaimsPrincipal principal,
        UserManager<ApplicationUser> users, SubscriptionService subscriptions, CancellationToken cancellationToken)
    {
        var user = await users.GetUserAsync(principal);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["planHandle"] = ["A plan handle is required."] });
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return Results.Problem("Your account needs an email address to subscribe.", statusCode: StatusCodes.Status422UnprocessableEntity);
        }

        var result = await subscriptions.SubscribeAsync(user.Id, user.Email, request.PlanHandle.Trim(), cancellationToken);
        if (result is null)
        {
            return Results.Problem("This plan is unavailable for signup.", statusCode: StatusCodes.Status404NotFound);
        }

        var (subscription, created) = result.Value;
        return subscription.State switch
        {
            "failed_to_create" => Results.Problem("Maxio could not enroll this account in the plan.",
                statusCode: StatusCodes.Status422UnprocessableEntity),
            _ when SubscriptionService.IsEnrollmentPending(subscription.State, subscription.NextBillingDate) =>
                Results.Accepted(value: subscription),
            _ => created ? Results.Json(subscription, statusCode: StatusCodes.Status201Created) : Results.Ok(subscription)
        };
    }

    private static async Task<IResult> ListSubscriptionsAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users,
        SubscriptionService subscriptions, CancellationToken cancellationToken)
    {
        var user = await users.GetUserAsync(principal);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        return Results.Ok(new MySubscriptionsResponse(await subscriptions.ListSubscriptionsAsync(user.Id, cancellationToken)));
    }

    private static async ValueTask<object?> HandleBillingErrorsAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        try
        {
            return await next(context);
        }
        catch (MaxioException ex)
        {
            var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<SubscriptionEndpoints>>();
            logger.LogWarning("Maxio billing request failed. Upstream status {UpstreamStatus}, timeout {TimedOut}, configuration missing or invalid {Unconfigured}.",
                ex.UpstreamStatus, ex.TimedOut, ex.Unconfigured);

            return ex switch
            {
                { SubscriptionRejected: true } => Results.Problem("Maxio could not enroll this account in the plan.",
                    statusCode: StatusCodes.Status422UnprocessableEntity),
                { Unconfigured: true } or { UpstreamStatus: HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable } =>
                    Results.Problem("Subscription billing is unavailable.", statusCode: StatusCodes.Status503ServiceUnavailable),
                { TimedOut: true } => Results.Problem("The billing service timed out.", statusCode: StatusCodes.Status504GatewayTimeout),
                _ => Results.Problem("The billing service returned an unexpected response.", statusCode: StatusCodes.Status502BadGateway)
            };
        }
    }
}
