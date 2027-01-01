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
            .WithTags("Subscriptions")
            .RequireAuthorization(new AuthorizationPolicyBuilder(JwtBearerDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser()
                .RequireClaim(ClaimTypes.NameIdentifier)
                .Build())
            .AddEndpointFilter(HandleBillingErrorsAsync);

        routes.MapGet("/subscription-plans", ListPlansAsync)
            .Produces<ListSubscriptionPlansResponse>()
            .WithName("ListSubscriptionPlans");

        routes.MapPost("/subscriptions", SubscribeAsync)
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .Produces<SubscriptionDto>()
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .WithName("Subscribe");

        routes.MapGet("/my-subscriptions", ListMySubscriptionsAsync)
            .Produces<ListMySubscriptionsResponse>()
            .WithName("ListMySubscriptions");
    }

    private static async Task<IResult> ListPlansAsync(SubscriptionBilling billing, CancellationToken cancellationToken)
    {
        var plans = await billing.ListPlansAsync(cancellationToken);
        return Results.Ok(new ListSubscriptionPlansResponse(plans));
    }

    private static async Task<IResult> ListMySubscriptionsAsync(HttpContext context,
        UserManager<ApplicationUser> users, SubscriptionBilling billing, CancellationToken cancellationToken)
    {
        var user = await users.GetUserAsync(context.User);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var subscriptions = await billing.ListSubscriptionsAsync(user.Id, cancellationToken);
        return Results.Ok(new ListMySubscriptionsResponse(subscriptions));
    }

    private static async Task<IResult> SubscribeAsync(SubscribeRequest request, HttpContext context,
        UserManager<ApplicationUser> users, SubscriptionBilling billing, CancellationToken cancellationToken)
    {
        var user = await users.GetUserAsync(context.User);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var handle = request.PlanHandle?.Trim();
        if (string.IsNullOrWhiteSpace(handle) || handle.Length > 255)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["planHandle"] = ["Enter a plan handle of 1 to 255 characters."]
            });
        }

        if (!IsValidName(request.FirstName) || !IsValidName(request.LastName))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["name"] = ["Enter 1 to 100 characters for each name you provide."]
            });
        }

        if (string.IsNullOrWhiteSpace(user.Email))
        {
            return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity,
                title: "Add an email address to your account before subscribing.");
        }

        var (subscription, created) = await billing.SubscribeAsync(user, handle, request, cancellationToken);
        if (subscription is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Subscription plan unavailable.");
        }

        return created
            ? Results.Json(subscription, statusCode: StatusCodes.Status201Created)
            : Results.Ok(subscription);
    }

    private static bool IsValidName(string? name) => name is null || name.Trim().Length is > 0 and <= 100;

    private static async ValueTask<object?> HandleBillingErrorsAsync(EndpointFilterInvocationContext invocation,
        EndpointFilterDelegate next)
    {
        var response = invocation.HttpContext.Response;
        response.Headers.CacheControl = "no-store";
        try
        {
            return await next(invocation);
        }
        catch (MaxioException exception)
        {
            var logger = invocation.HttpContext.RequestServices.GetRequiredService<ILogger<SubscriptionEndpoints>>();
            logger.LogWarning("Billing operation {Operation} failed with upstream status {StatusCode}.",
                exception.Operation, exception.StatusCode);

            if (exception.RetryAfter is not null)
            {
                response.Headers.RetryAfter = exception.RetryAfter.ToString();
            }

            if (exception.WriteRejected)
            {
                return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity,
                    title: "The billing provider rejected the signup.");
            }

            if (exception.ConfigurationMissing || exception.StatusCode is null or HttpStatusCode.TooManyRequests or
                HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout or HttpStatusCode.RequestTimeout)
            {
                return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "Subscription billing is temporarily unavailable.");
            }

            return Results.Problem(statusCode: StatusCodes.Status502BadGateway,
                title: "Subscription billing received an unexpected provider response.");
        }
    }
}
