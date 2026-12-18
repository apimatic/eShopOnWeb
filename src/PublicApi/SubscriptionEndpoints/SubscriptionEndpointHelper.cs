using System;
using System.Security.Claims;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed record AuthenticatedShopper(string CustomerReference, string Email, string DisplayName);

internal static class SubscriptionEndpointHelper
{
    public static async Task<AuthenticatedShopper?> ResolveShopperAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        var userName = principal.Identity?.Name
            ?? principal.FindFirst(ClaimTypes.Name)?.Value
            ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value
            ?? principal.FindFirst(ClaimTypes.Email)?.Value
            ?? principal.FindFirst("sub")?.Value;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var applicationUser = await userManager.FindByNameAsync(userName);
        if (applicationUser != null)
        {
            var email = !string.IsNullOrWhiteSpace(applicationUser.Email) ? applicationUser.Email : userName;
            var displayName = !string.IsNullOrWhiteSpace(applicationUser.UserName) ? applicationUser.UserName : email;
            return new AuthenticatedShopper(applicationUser.Id, email, displayName);
        }

        var fallbackEmail = userName.Contains('@') ? userName : $"{userName}@eshop.local";
        return new AuthenticatedShopper(userName, fallbackEmail, userName);
    }

    public static IResult MapException(Exception exception, ILogger logger)
    {
        switch (exception)
        {
            case BillingValidationException validation:
                return Results.BadRequest(new ErrorDetails
                {
                    StatusCode = StatusCodes.Status400BadRequest,
                    Message = validation.Message
                });
            case BillingConfigurationException configuration:
                logger.LogError(configuration, "Maxio billing configuration is invalid");
                return Results.Json(
                    new ErrorDetails
                    {
                        StatusCode = StatusCodes.Status503ServiceUnavailable,
                        Message = configuration.Message
                    },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            case MaxioApiException api:
                var statusCode = MapMaxioStatusCode(api.StatusCode);
                var message = api.Errors.Count > 0 ? string.Join(" ", api.Errors) : api.Message;
                logger.LogError(api, "Maxio billing request failed with upstream status {MaxioStatusCode}", api.StatusCode);
                return Results.Json(
                    new ErrorDetails
                    {
                        StatusCode = statusCode,
                        Message = message
                    },
                    statusCode: statusCode);
            default:
                throw exception;
        }
    }

    private static int MapMaxioStatusCode(int maxioStatusCode)
    {
        return maxioStatusCode switch
        {
            404 => StatusCodes.Status404NotFound,
            409 => StatusCodes.Status409Conflict,
            422 => StatusCodes.Status422UnprocessableEntity,
            429 => StatusCodes.Status503ServiceUnavailable,
            >= 500 => StatusCodes.Status502BadGateway,
            _ => StatusCodes.Status502BadGateway
        };
    }
}
