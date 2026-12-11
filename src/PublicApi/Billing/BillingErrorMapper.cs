using System;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The one place billing failures become HTTP statuses. Caller-fixable problems keep a 4xx; our credentials,
/// our quota, provider outages and unknowns are 5xx. Messages are the exceptions' caller-safe messages.
/// </summary>
public static class BillingErrorMapper
{
    public static bool TryMap(Exception exception, out int statusCode, out string message)
    {
        (statusCode, message) = exception switch
        {
            UnknownPlanException e => (StatusCodes.Status400BadRequest, e.Message),
            BillingUserNotFoundException e => (StatusCodes.Status401Unauthorized, e.Message),
            BillingOperationInProgressException e => (StatusCodes.Status409Conflict, e.Message),

            BillingProviderException { Kind: BillingFailureKind.Rejected } e => (StatusCodes.Status422UnprocessableEntity, e.Message),
            BillingProviderException { Kind: BillingFailureKind.Unavailable, ProviderStatusCode: 429 } e => (StatusCodes.Status503ServiceUnavailable, e.Message),
            BillingProviderException { Kind: BillingFailureKind.Unavailable } e => (StatusCodes.Status502BadGateway, e.Message),
            BillingProviderException { Kind: BillingFailureKind.Timeout } e => (StatusCodes.Status504GatewayTimeout, e.Message),
            // An unconfirmed write that this request could not settle. Retrying is safe: the next attempt
            // re-reads Maxio by reference before it writes again.
            BillingProviderException { Kind: BillingFailureKind.OutcomeUnknown } => (StatusCodes.Status503ServiceUnavailable,
                "Your billing account could not be confirmed yet; please retry shortly."),

            _ => (0, string.Empty),
        };
        return statusCode != 0;
    }
}
