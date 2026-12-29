using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>One mapping from failure kind to HTTP outcome, shared by every payment endpoint.</summary>
public static class PaymentEndpoint
{
    public static string UserOf(ClaimsPrincipal user) =>
        user.Identity?.Name ?? throw new PaymentProblem(401, "unauthenticated", "The token carries no user name.");

    public static async Task<IResult> Run(ILogger log, Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (PaymentProblem p)
        {
            return Results.Json(new { error = p.Code, message = p.Message }, statusCode: p.Status);
        }
        catch (PayPalException ex)
        {
            if (ex.UnknownOutcome)
                return Results.Json(new
                {
                    error = "paypal_outcome_unknown",
                    message = "PayPal did not give a usable answer; the action may or may not have happened. Repeat the same request: it will settle against PayPal's record.",
                    payPalDebugId = ex.DebugId
                }, statusCode: 504);
            // Our credentials or quota are not the caller's fault; a rejected request is.
            var status = ex.Status switch { 401 or 403 => 502, 429 => 503, >= 400 and < 500 => 422, _ => 502 };
            return Results.Json(new { error = "paypal_error", payPalError = ex.Name, issue = ex.Issue, payPalDebugId = ex.DebugId, message = ex.Message }, statusCode: status);
        }
        catch (Microsoft.EntityFrameworkCore.DbUpdateException ex)
        {
            log.LogError(ex, "Database update failed");
            return Results.Json(new { error = "conflict", message = "The request conflicts with an earlier one; repeat it." }, statusCode: 409);
        }
    }
}
