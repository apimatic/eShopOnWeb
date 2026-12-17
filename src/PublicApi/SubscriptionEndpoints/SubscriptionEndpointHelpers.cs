using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointHelpers
{
    public static string? GetUserName(ClaimsPrincipal? user)
    {
        if (user is null)
        {
            return null;
        }

        var identityName = user.Identity?.Name;
        if (!string.IsNullOrWhiteSpace(identityName))
        {
            return identityName.Trim();
        }

        var claimTypes = new[]
        {
            ClaimTypes.Name,
            "name",
            "unique_name",
            ClaimTypes.Email,
            "email",
            "sub"
        };

        foreach (var claimType in claimTypes)
        {
            var value = user.FindFirst(claimType)?.Value;
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }

    public static IResult FromMaxioApiException(MaxioApiException exception)
    {
        var isClientError = exception.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity;
        var statusCode = isClientError ? (int)exception.StatusCode : StatusCodes.Status502BadGateway;
        var error = isClientError
            ? "Maxio rejected the billing request."
            : "The Maxio billing service request failed.";

        return Results.Json(new
        {
            error,
            errors = exception.Errors
        }, statusCode: statusCode);
    }

    public static IResult FromConfigurationException(MaxioConfigurationException exception)
    {
        return Results.Json(new
        {
            error = "Maxio billing is not configured.",
            detail = exception.Message
        }, statusCode: StatusCodes.Status500InternalServerError);
    }

    public static IResult FromValidationException(SubscriptionValidationException exception)
    {
        return Results.BadRequest(new { error = exception.Message });
    }

    public static IResult FromPlanNotFoundException(SubscriptionPlanNotFoundException exception)
    {
        return Results.BadRequest(new { error = exception.Message });
    }
}
