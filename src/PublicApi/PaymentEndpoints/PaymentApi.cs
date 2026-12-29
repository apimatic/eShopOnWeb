using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Common request envelope: who is calling (from the JWT) and the request's cancellation token.</summary>
public abstract class CallerRequest : BaseRequest
{
    public string Buyer { get; set; } = string.Empty;
    public CancellationToken Ct { get; set; }

    public static string? NameOf(ClaimsPrincipal user) => user.Identity?.Name ?? user.FindFirstValue(ClaimTypes.Name);
}

public static class PaymentApi
{
    /// <summary>One translation of every failure kind into an HTTP answer, shared by every payment endpoint.</summary>
    public static async Task<IResult> Run<T>(ILogger logger, Func<Task<T>> work, int successStatus = StatusCodes.Status200OK)
    {
        try
        {
            var result = await work();
            return successStatus == StatusCodes.Status200OK ? Results.Ok(result) : Results.Json(result, statusCode: successStatus);
        }
        catch (PaymentException ex)
        {
            return Results.Json(new { error = ex.Code, message = ex.Message, debugId = ex.DebugId, outcomeUnknown = ex.OutcomeUnknown }, statusCode: ex.Status);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Never echo exception messages: they could carry card data or internals.
            logger.LogError(ex, "Unexpected failure in a payment endpoint.");
            return Results.Json(new { error = "unexpected_error", message = "An unexpected error occurred." }, statusCode: 500);
        }
    }

    public static IResult Unauthorized() => Results.Json(new { error = "unauthenticated", message = "No caller identity in the token." }, statusCode: 401);

    public static int? ParseId(string? s) => int.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var i) ? i : null;
}
