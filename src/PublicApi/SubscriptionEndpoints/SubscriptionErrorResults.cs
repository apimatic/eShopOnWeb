using System.Linq;
using Ardalis.Result;
using AspResult = Microsoft.AspNetCore.Http.IResult;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// One mapping from service-result status to caller-facing HTTP status, shared by every
/// subscription endpoint: caller faults keep their status; the billing system's own failures
/// and unsettled outcomes are 5xx.
/// </summary>
internal static class SubscriptionErrorResults
{
    public static AspResult Failure<T>(Result<T> result)
    {
        // Invalid results carry their messages in ValidationErrors, not Errors — surface both.
        var errors = result.Errors
            .Concat(result.ValidationErrors?.Select(v => v.ErrorMessage).Where(m => !string.IsNullOrWhiteSpace(m))
                    ?? Enumerable.Empty<string>())
            .Distinct()
            .ToArray();

        return result.Status switch
        {
            // The caller's request was rejected (e.g. a plan this app does not offer).
            ResultStatus.Invalid => Json(errors, StatusCodes.Status400BadRequest),

            // The configured product family (or customer) does not exist at the provider.
            ResultStatus.NotFound => Json(errors, StatusCodes.Status404NotFound),

            // A write's outcome is unsettled — the claim will be reconciled; retry later.
            ResultStatus.Error when errors.Contains(MaxioSubscriptionService.OutcomePendingErrorCode) =>
                Json(errors, StatusCodes.Status503ServiceUnavailable),

            // The billing system did not produce a definite answer.
            ResultStatus.Error => Json(errors, StatusCodes.Status502BadGateway),

            _ => Json(errors, StatusCodes.Status500InternalServerError)
        };
    }

    private static AspResult Json(string[] errors, int statusCode) =>
        Results.Json(new { errors }, statusCode: statusCode);
}