using System;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionReferences
{
    // Maxio enforces uniqueness of customer.reference. The stable login name is used as the
    // shared identifier: unlike a database row id it survives database reseeds (the in-memory
    // provider used for local development creates new user ids on every restart).
    public static string Customer(string stableUserKey) => $"eshoponweb:user:{stableUserKey}";

    // A deterministic subscription reference lets a repeated subscribe request return the
    // subscription that was already created instead of enrolling the shopper twice.
    public static string Subscription(string stableUserKey, string planHandle) =>
        $"eshoponweb:sub:{stableUserKey}:{planHandle}";

    public static string StableUserKey(ApplicationUser user) =>
        $"{(user.NormalizedUserName ?? user.UserName ?? user.Id).Trim().ToUpperInvariant()}";
}

internal static class SubscriptionUserResolver
{
    public static async Task<ApplicationUser?> ResolveAsync(HttpContext context,
        UserManager<ApplicationUser> userManager)
    {
        // IdentityTokenClaimService puts the username/email in ClaimTypes.Name.
        var userName = context.User.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        return await userManager.FindByNameAsync(userName);
    }
}

internal static class SubscriptionEndpointErrors
{
    public static IResult FromMaxio(MaxioApiException exception, ILogger logger)
    {
        logger.LogWarning(exception, "Maxio request failed with status {Status}", (int)exception.StatusCode);

        return exception.StatusCode switch
        {
            HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict =>
                Results.Problem(title: "Billing provider rejected the request", detail: exception.Message,
                    statusCode: (int)exception.StatusCode),
            HttpStatusCode.NotFound =>
                Results.Problem(title: "Billing resource not found", detail: exception.Message, statusCode: 404),
            HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout or HttpStatusCode.ServiceUnavailable =>
                Results.Problem(title: "Billing provider is temporarily unavailable", detail: exception.Message,
                    statusCode: 503),
            _ => Results.Problem(title: "Billing provider error", detail: exception.Message, statusCode: 502)
        };
    }

    public static IResult FromOptions(OptionsValidationException exception, ILogger logger)
    {
        logger.LogError(exception, "Maxio configuration is missing or invalid");
        return Results.Problem(title: "Subscription billing is not configured", statusCode: 503);
    }
}
