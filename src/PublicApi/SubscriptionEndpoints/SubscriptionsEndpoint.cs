using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionsEndpoint(ILogger<SubscriptionsEndpoint> logger) : IEndpoint
{
    internal const string AuthenticationScheme = "SubscriptionBearer";

    public void AddRoute(IEndpointRouteBuilder app)
    {
        var routes = app.MapGroup("/api")
            .RequireAuthorization(new AuthorizationPolicyBuilder(AuthenticationScheme)
                .RequireAuthenticatedUser()
                .RequireClaim(ClaimTypes.NameIdentifier)
                .Build())
            .WithTags("Subscriptions")
            .AddEndpointFilter(async (context, next) =>
            {
                try
                {
                    return await next(context);
                }
                catch (BillingException exception)
                {
                    return Results.Problem(title: exception.Message, statusCode: exception.StatusCode);
                }
                catch (Exception exception) when (exception is SqlException or DbUpdateException)
                {
                    logger.LogError("The subscription endpoint could not access the Identity database.");
                    return Results.Problem(title: "Subscription billing is temporarily unavailable.",
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }
            });

        routes.MapGet("/subscription-plans", ListPlansAsync)
            .Produces<SubscriptionPlanResponse[]>()
            .WithSummary("List plans available for card-free subscription.");

        routes.MapPost("/subscriptions", EnrollAsync)
            .Produces<SubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<SubscriptionResponse>()
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .WithSummary("Subscribe the authenticated shopper to a plan by handle.");

        routes.MapGet("/my-subscriptions", ListSubscriptionsAsync)
            .Produces<SubscriptionResponse[]>()
            .WithSummary("List the authenticated shopper's subscriptions.");
    }

    private static async Task<IResult> ListPlansAsync(SubscriptionService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.ListPlansAsync(cancellationToken));

    private static async Task<IResult> EnrollAsync(CreateSubscriptionRequest request, ClaimsPrincipal principal,
        UserManager<ApplicationUser> userManager, SubscriptionService service, CancellationToken cancellationToken)
    {
        var handle = request.ProductHandle?.Trim();
        if (string.IsNullOrEmpty(handle))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["productHandle"] = new[] { "Select a subscription plan by its product handle." }
            });
        }

        var user = await userManager.GetUserAsync(principal);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var enrollment = await service.EnrollAsync(user, handle, cancellationToken);
        return enrollment.Created ? Results.Created((string?)null, enrollment.Subscription) : Results.Ok(enrollment.Subscription);
    }

    private static async Task<IResult> ListSubscriptionsAsync(ClaimsPrincipal principal,
        UserManager<ApplicationUser> userManager, SubscriptionService service, CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(principal);
        return user is null
            ? Results.Unauthorized()
            : Results.Ok(await service.ListForUserAsync(user, cancellationToken));
    }
}

public sealed record CreateSubscriptionRequest(string? ProductHandle);

public sealed record SubscriptionPlanResponse(string ProductHandle, string Name, string? Description,
    long PriceInCents, string Currency, int Interval, string IntervalUnit);

public sealed record SubscriptionResponse(long Id, string ProductHandle, string PlanName, long PriceInCents,
    string Currency, int Interval, string IntervalUnit, string State, DateTimeOffset? NextBillingAt,
    string PaymentCollectionMethod);
