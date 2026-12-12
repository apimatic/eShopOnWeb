using System;
using System.Net;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public enum BillingFailure
{
    /// <summary>The caller asked for something invalid (e.g. a plan that is not offered).</summary>
    InvalidRequest,
    /// <summary>Maxio refused the caller's request for a reason the caller can act on (validation).</summary>
    Rejected,
    /// <summary>Our side is misconfigured or our credentials/quota failed — not the caller's fault.</summary>
    ProviderUnavailable,
    /// <summary>Maxio was throttling or temporarily unable to answer; retrying later may succeed.</summary>
    TemporarilyUnavailable,
    /// <summary>No answer within the budget; for a write the outcome is unknown and a retry converges.</summary>
    Timeout,
}

/// <summary>
/// The single failure type the billing layer raises. <see cref="Exception.Message"/> is caller-safe:
/// it never contains SDK type names, URLs or credentials.
/// </summary>
public sealed class BillingException : Exception
{
    public BillingException(BillingFailure failure, string message, HttpStatusCode? providerStatus = null, Exception? inner = null)
        : base(message, inner)
    {
        Failure = failure;
        ProviderStatus = providerStatus;
    }

    public BillingFailure Failure { get; }

    /// <summary>The HTTP status Maxio answered with, when it answered.</summary>
    public HttpStatusCode? ProviderStatus { get; }

    /// <summary>The status this API answers with for this failure.</summary>
    public int HttpStatus => Failure switch
    {
        BillingFailure.InvalidRequest => StatusCodes.Status400BadRequest,
        BillingFailure.Rejected => StatusCodes.Status422UnprocessableEntity,
        BillingFailure.TemporarilyUnavailable => StatusCodes.Status503ServiceUnavailable,
        BillingFailure.Timeout => StatusCodes.Status504GatewayTimeout,
        _ => StatusCodes.Status502BadGateway,
    };

}
