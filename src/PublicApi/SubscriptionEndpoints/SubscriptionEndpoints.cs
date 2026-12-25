using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class SubscriptionEndpoints
{
    public static IEndpointRouteBuilder MapSubscriptionEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", GetPlansAsync)
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .WithTags("Subscriptions")
            .Produces<SubscriptionPlanResponse[]>();

        app.MapPost("api/subscriptions", SubscribeAsync)
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .WithTags("Subscriptions")
            .Produces<MySubscriptionResponse>(StatusCodes.Status201Created)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status502BadGateway);

        app.MapGet("api/my-subscriptions", GetMySubscriptionsAsync)
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .WithTags("Subscriptions")
            .Produces<MySubscriptionResponse[]>();

        return app;
    }

    private static async Task<IResult> GetPlansAsync(
        SubscriptionBillingService billing,
        CancellationToken cancellationToken)
    {
        try
        {
            return Results.Ok(await billing.GetPlansAsync(cancellationToken));
        }
        catch (MaxioApiException)
        {
            return Results.Problem("The billing service could not return plans.", statusCode: StatusCodes.Status502BadGateway);
        }
        catch (HttpRequestException)
        {
            return Results.Problem("The billing service is unavailable.", statusCode: StatusCodes.Status502BadGateway);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Results.Problem("The billing service timed out.", statusCode: StatusCodes.Status502BadGateway);
        }
    }

    private static async Task<IResult> SubscribeAsync(
        SubscribeRequest? request,
        HttpContext context,
        UserManager<ApplicationUser> userManager,
        SubscriptionBillingService billing,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request?.PlanHandle))
        {
            return Results.BadRequest(new { error = "planHandle is required." });
        }

        var user = await GetCurrentUserAsync(context, userManager);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            var subscription = await billing.SubscribeAsync(user, request.PlanHandle, cancellationToken);
            return Results.Created($"/api/my-subscriptions", subscription);
        }
        catch (SubscriptionPlanNotFoundException)
        {
            return Results.NotFound(new { error = "The requested subscription plan is not available." });
        }
        catch (SubscriptionUserEmailRequiredException)
        {
            return Results.BadRequest(new { error = "Add an email address to your eShop account before subscribing." });
        }
        catch (SubscriptionRequiresPaymentMethodException)
        {
            return Results.BadRequest(new { error = "This plan requires a payment method, which this subscription flow does not collect." });
        }
        catch (SubscriptionInProgressException)
        {
            return Results.Conflict(new { error = "A subscription request for this plan is already being processed." });
        }
        catch (SubscriptionOutcomeUnknownException)
        {
            return Results.Conflict(new { error = "Maxio is reconciling an earlier subscription request. Check your subscriptions before trying again." });
        }
        catch (MaxioApiException exception)
        {
            loggerFactory.CreateLogger("MaxioSubscriptions").LogWarning(
                "Maxio subscription operation failed with HTTP {StatusCode}.", (int)exception.StatusCode);
            return Results.Problem("The billing service could not complete the subscription.", statusCode: StatusCodes.Status502BadGateway);
        }
        catch (HttpRequestException)
        {
            return Results.Problem("The billing service is unavailable.", statusCode: StatusCodes.Status502BadGateway);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Results.Problem("The billing service timed out. Check your subscriptions before trying again.", statusCode: StatusCodes.Status502BadGateway);
        }
    }

    private static async Task<IResult> GetMySubscriptionsAsync(
        HttpContext context,
        UserManager<ApplicationUser> userManager,
        SubscriptionBillingService billing,
        CancellationToken cancellationToken)
    {
        var user = await GetCurrentUserAsync(context, userManager);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            return Results.Ok(await billing.GetMySubscriptionsAsync(user, cancellationToken));
        }
        catch (MaxioApiException)
        {
            return Results.Problem("The billing service could not return your subscriptions.", statusCode: StatusCodes.Status502BadGateway);
        }
        catch (HttpRequestException)
        {
            return Results.Problem("The billing service is unavailable.", statusCode: StatusCodes.Status502BadGateway);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Results.Problem("The billing service timed out.", statusCode: StatusCodes.Status502BadGateway);
        }
    }

    private static Task<ApplicationUser?> GetCurrentUserAsync(HttpContext context, UserManager<ApplicationUser> userManager)
    {
        var username = context.User.Identity?.Name;
        return string.IsNullOrWhiteSpace(username)
            ? Task.FromResult<ApplicationUser?>(null)
            : userManager.FindByNameAsync(username);
    }
}
