using System;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.Infrastructure.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Shared plumbing for the subscription endpoints: turning the JWT into a Maxio <see cref="Subscriber"/>,
/// mapping the Maxio models onto the API's DTOs, and translating Maxio failures into HTTP results.
/// </summary>
internal static class SubscriptionEndpointsSupport
{
    /// <summary>
    /// Builds the <see cref="Subscriber"/> for the authenticated caller. The identity comes from
    /// the verified JWT, never from the request body.
    /// </summary>
    /// <returns>The subscriber, or <c>null</c> when the token carries no usable identity.</returns>
    public static Subscriber? ResolveSubscriber(ClaimsPrincipal? principal)
    {
        if (principal?.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        var key = principal.FindFirst(ClaimTypes.Name)?.Value
                  ?? principal.FindFirst("preferred_username")?.Value
                  ?? principal.FindFirst(ClaimTypes.Upn)?.Value
                  ?? principal.FindFirst("sub")?.Value;

        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        // eShopOnWeb issues usernames that are email addresses, which is what Maxio needs on the
        // customer record. Anything else is rejected up front rather than sent to Maxio to fail on.
        var email = principal.FindFirst(ClaimTypes.Email)?.Value
                    ?? (key.Contains('@', StringComparison.Ordinal) ? key : null);

        if (string.IsNullOrWhiteSpace(email))
        {
            return null;
        }

        var (firstName, lastName) = SplitName(email);

        return new Subscriber
        {
            Key = key,
            Email = email,
            FirstName = firstName,
            LastName = lastName,
        };
    }

    /// <summary>
    /// Maxio requires a first and last name on a customer. eShopOnWeb's identity carries only a
    /// username, so the name is derived from the email's local part and domain.
    /// </summary>
    private static (string FirstName, string LastName) SplitName(string email)
    {
        var at = email.IndexOf('@');
        if (at <= 0 || at == email.Length - 1)
        {
            return (email, "Subscriber");
        }

        return (email.Substring(0, at), email.Substring(at + 1));
    }

    public static SubscriptionPlanDto ToDto(MaxioPlan plan) => new()
    {
        Handle = plan.Handle ?? string.Empty,
        Name = plan.Name ?? plan.Handle ?? string.Empty,
        Description = plan.Description,
        PriceInCents = plan.PriceInCents,
        Interval = plan.Interval,
        IntervalUnit = plan.IntervalUnit,
        RequiresPaymentMethod = plan.RequireCreditCard,
        Taxable = plan.Taxable,
    };

    public static SubscriptionDto ToDto(MaxioSubscription subscription) => new()
    {
        Id = subscription.Id,
        State = subscription.State ?? string.Empty,
        IsActive = !subscription.IsTerminated,
        PlanHandle = subscription.Product?.Handle ?? string.Empty,
        PlanName = subscription.Product?.Name,
        AmountInCents = subscription.ProductPriceInCents,
        Currency = subscription.Currency,
        NextBillingAt = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
        CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        CanceledAt = subscription.CanceledAt,
        CreatedAt = subscription.CreatedAt,
    };

    /// <summary>
    /// Maps an exception raised while talking to Maxio onto an HTTP result, so a billing problem
    /// reads as a billing problem rather than as a generic server error.
    /// </summary>
    public static IResult ToResult(Exception exception, ILogger logger)
    {
        switch (exception)
        {
            case MaxioNotConfiguredException notConfigured:
                logger.LogError(notConfigured, "Maxio billing is not configured.");
                return Results.Json(
                    new { statusCode = StatusCodes.Status503ServiceUnavailable, message = notConfigured.Message },
                    statusCode: StatusCodes.Status503ServiceUnavailable);

            case MaxioPlanNotFoundException planNotFound:
                return Results.NotFound(new { statusCode = StatusCodes.Status404NotFound, message = planNotFound.Message });

            case MaxioApiException maxio:
                return MapMaxioFailure(maxio, logger);

            default:
                logger.LogError(exception, "Unexpected failure while serving a subscription request.");
                return Results.Json(
                    new { statusCode = StatusCodes.Status500InternalServerError, message = "An unexpected error occurred." },
                    statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static IResult MapMaxioFailure(MaxioApiException exception, ILogger logger)
    {
        logger.LogWarning(exception, "Maxio billing request failed.");

        return exception.StatusCode switch
        {
            HttpStatusCode.NotFound => Results.NotFound(new
            {
                statusCode = (int)exception.StatusCode,
                message = "The requested resource was not found in Maxio.",
                errors = exception.Errors,
            }),
            HttpStatusCode.Conflict => Results.Conflict(new
            {
                statusCode = (int)exception.StatusCode,
                message = "The request was rejected by Maxio as a duplicate submission.",
                errors = exception.Errors,
            }),
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => Results.Json(new
            {
                statusCode = (int)exception.StatusCode,
                message = "Maxio rejected the configured credentials.",
                errors = exception.Errors,
            }, statusCode: (int)exception.StatusCode),
            _ => Results.Json(new
            {
                statusCode = StatusCodes.Status400BadRequest,
                message = "Maxio rejected the request.",
                errors = exception.Errors,
            }, statusCode: StatusCodes.Status400BadRequest),
        };
    }
}