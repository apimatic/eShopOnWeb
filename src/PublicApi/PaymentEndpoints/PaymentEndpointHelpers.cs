using System;
using System.Globalization;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public static class PaymentEndpointHelpers
{
    /// <summary>The caller's identity as set by the token (same value the storefront uses as buyer id).</summary>
    public static string? BuyerId(ClaimsPrincipal user) => user.Identity?.Name;

    /// <summary>Runs a payment action and turns failures into distinct, caller-safe HTTP results.</summary>
    public static async Task<IResult> ExecuteAsync(ClaimsPrincipal user, ILogger logger, Func<string, Task<IResult>> action)
    {
        var buyer = BuyerId(user);
        if (string.IsNullOrEmpty(buyer)) return Results.Unauthorized();
        try
        {
            return await action(buyer);
        }
        catch (PaymentRuleException ex)
        {
            return Results.Json(new { message = ex.Message }, statusCode: ex.StatusCode);
        }
        catch (PayPalException ex)
        {
            logger.LogWarning("Payment action failed: providerStatus={Status} name={Name} debugId={DebugId} unknown={Unknown}",
                ex.ProviderStatus, ex.ProviderName, ex.DebugId, ex.OutcomeUnknown);
            if (ex.OutcomeUnknown)
                return Results.Json(new { message = "PayPal did not give a usable answer, so the outcome is unknown. Repeating the same request is safe.", debugId = ex.DebugId },
                    statusCode: StatusCodes.Status504GatewayTimeout);
            return ex.ProviderStatus switch
            {
                401 or 403 => Results.Json(new { message = "The payment provider is unavailable." }, statusCode: StatusCodes.Status502BadGateway),
                429 => Results.Json(new { message = "The payment provider is busy; try again shortly." }, statusCode: StatusCodes.Status503ServiceUnavailable),
                409 => Results.Json(new { message = ex.Message, debugId = ex.DebugId }, statusCode: StatusCodes.Status409Conflict),
                >= 400 and < 500 => Results.Json(new { message = ex.Message, code = ex.ProviderName, debugId = ex.DebugId }, statusCode: StatusCodes.Status422UnprocessableEntity),
                _ => Results.Json(new { message = ex.Message, debugId = ex.DebugId }, statusCode: StatusCodes.Status502BadGateway),
            };
        }
    }

    public static bool TryParseInstant(string? raw, out DateTimeOffset value) =>
        DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces, out value);
}
