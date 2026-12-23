using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// JWT-protected subscription endpoints backed by Maxio Advanced Billing.
/// </summary>
public sealed class SubscriptionEndpoints : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", GetPlansAsync)
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .WithTags("SubscriptionEndpoints")
            .Produces<SubscriptionPlanResponse[]>();

        app.MapPost("api/subscriptions", CreateSubscriptionAsync)
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .WithTags("SubscriptionEndpoints")
            .Produces<MySubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<MySubscriptionResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status409Conflict);

        app.MapGet("api/my-subscriptions", GetMySubscriptionsAsync)
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .WithTags("SubscriptionEndpoints")
            .Produces<MySubscriptionResponse[]>();
    }

    private static bool TryGetUserId(HttpContext context, out string userId)
    {
        userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
        return !string.IsNullOrWhiteSpace(userId);
    }

    private static async Task<IResult> GetPlansAsync(
        HttpContext context,
        SubscriptionBillingService service,
        ILogger<SubscriptionEndpoints> logger,
        CancellationToken cancellationToken)
    {
        if (!TryGetUserId(context, out _))
        {
            return Results.Unauthorized();
        }

        try
        {
            return Results.Ok(await service.GetPlansAsync(cancellationToken));
        }
        catch (MaxioApiException exception)
        {
            logger.LogWarning("Maxio {Operation} failed with HTTP {StatusCode} while listing plans.", exception.Operation, (int)exception.StatusCode);
            return Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "Maxio Advanced Billing could not return subscription plans.");
        }
        catch (MaxioCatalogConfigurationException)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "The configured Maxio product family is unavailable.");
        }
    }

    private static async Task<IResult> CreateSubscriptionAsync(
        SubscribeToPlanRequest request,
        HttpContext context,
        SubscriptionBillingService service,
        ILogger<SubscriptionEndpoints> logger,
        CancellationToken cancellationToken)
    {
        if (!TryGetUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                [nameof(request.PlanHandle)] = ["A planHandle is required."]
            });
        }

        try
        {
            var result = await service.SubscribeAsync(userId, request.PlanHandle, cancellationToken);
            return result.CreatedNow
                ? Results.Created("/api/my-subscriptions", result.Subscription)
                : Results.Ok(result.Subscription);
        }
        catch (SubscriptionPlanNotAvailableException)
        {
            return Results.BadRequest(new { error = "The selected plan is not available." });
        }
        catch (SubscriptionPlanRequiresPaymentMethodException)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status422UnprocessableEntity,
                title: "This plan requires a payment method.",
                detail: "The subscription API does not collect payment details.");
        }
        catch (SubscriptionEnrollmentInProgressException)
        {
            return Results.Conflict(new { error = "A request for this plan is already being processed." });
        }
        catch (SubscriptionOutcomeUnknownException)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "The subscription result is not confirmed yet.",
                detail: "Check your subscriptions and retry after the current request finishes.");
        }
        catch (SubscriptionUserNotFoundException)
        {
            return Results.Unauthorized();
        }
        catch (SubscriptionUserEmailMissingException)
        {
            return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity, title: "An email address is required to create a Maxio customer.");
        }
        catch (MaxioApiException exception) when ((int)exception.StatusCode == StatusCodes.Status422UnprocessableEntity)
        {
            logger.LogInformation("Maxio {Operation} rejected a subscription request with HTTP {StatusCode}.", exception.Operation, (int)exception.StatusCode);
            return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity, title: "Maxio rejected this subscription request.");
        }
        catch (MaxioApiException exception)
        {
            logger.LogWarning("Maxio {Operation} failed with HTTP {StatusCode} while creating a subscription.", exception.Operation, (int)exception.StatusCode);
            return Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "Maxio Advanced Billing could not create the subscription.");
        }
        catch (MaxioCatalogConfigurationException)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "The configured Maxio product family is unavailable.");
        }
    }

    private static async Task<IResult> GetMySubscriptionsAsync(
        HttpContext context,
        SubscriptionBillingService service,
        ILogger<SubscriptionEndpoints> logger,
        CancellationToken cancellationToken)
    {
        if (!TryGetUserId(context, out var userId))
        {
            return Results.Unauthorized();
        }

        try
        {
            return Results.Ok(await service.GetMySubscriptionsAsync(userId, cancellationToken));
        }
        catch (MaxioApiException exception)
        {
            logger.LogWarning("Maxio {Operation} failed with HTTP {StatusCode} while listing subscriptions.", exception.Operation, (int)exception.StatusCode);
            return Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "Maxio Advanced Billing could not return subscriptions.");
        }
    }
}
