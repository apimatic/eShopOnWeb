using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>One place that maps payment failures to HTTP, so every endpoint answers a given failure the same way.</summary>
public static class PaymentResults
{
    public static async Task<IResult> RunAsync(Func<Task<IResult>> action, ILogger logger)
    {
        try
        {
            return await action();
        }
        catch (PaymentRuleException ex)
        {
            return Problem(ex.StatusCode, ex.Message);
        }
        catch (PayPalException ex)
        {
            logger.LogWarning("Payment failure {Failure}: HTTP {Status} debug_id={DebugId}", ex.Failure, ex.HttpStatus, ex.DebugId);
            return ex.Failure switch
            {
                PayPalFailure.Rejected => Problem(422, ex.Message, ex),
                PayPalFailure.NotFound => Problem(404, ex.Message, ex),
                PayPalFailure.ShopperActionRequired => Problem(409, ex.Message, ex),
                PayPalFailure.AuthorizationNotRenewable => Problem(409, ex.Message, ex),
                PayPalFailure.UnknownOutcome => Problem(502, "The payment provider did not confirm the outcome. Repeat the same request; it is safe to retry.", ex),
                _ => Problem(502, "The payment provider is unavailable. Try again shortly.", ex)
            };
        }
    }

    private static IResult Problem(int status, string message, PayPalException? ex = null) =>
        Results.Json(new { statusCode = status, message, paypalDebugId = ex?.DebugId, issues = ex?.Issues }, statusCode: status);
}
