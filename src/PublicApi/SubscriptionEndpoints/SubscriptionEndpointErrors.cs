using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointErrors
{
    public static async Task<ApplicationUser?> FindCurrentUserAsync(
        ClaimsPrincipal? principal,
        UserManager<ApplicationUser> userManager)
    {
        var userName = principal?.Identity?.Name;
        return string.IsNullOrWhiteSpace(userName)
            ? null
            : await userManager.FindByNameAsync(userName);
    }

    public static IResult ToProblem(MaxioBillingException exception)
    {
        var statusCode = exception.OutcomeMayBeUnknown
            ? StatusCodes.Status503ServiceUnavailable
            : exception.ProviderStatusCode switch
            {
                StatusCodes.Status429TooManyRequests => StatusCodes.Status503ServiceUnavailable,
                StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden => StatusCodes.Status502BadGateway,
                >= StatusCodes.Status400BadRequest and < StatusCodes.Status500InternalServerError => exception.ProviderStatusCode.Value,
                _ => StatusCodes.Status502BadGateway
            };

        return Results.Problem(
            title: exception.Message,
            statusCode: statusCode);
    }
}
