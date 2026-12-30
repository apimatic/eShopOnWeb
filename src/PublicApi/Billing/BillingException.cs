using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>What kind of failure a billing operation ended in; decides the HTTP status the caller gets.</summary>
public enum BillingFailure
{
    /// <summary>The caller's request is invalid (unknown plan handle, missing field) — 400.</summary>
    InvalidRequest,
    /// <summary>The subscription does not exist or is not the caller's — 404.</summary>
    NotFound,
    /// <summary>Maxio rejected the request for a business reason the caller can act on (422 from Maxio) — 422.</summary>
    Rejected,
    /// <summary>Maxio could not be reached, timed out, answered 5xx/401/403/429, or answered unreadably — 502/503.</summary>
    ProviderUnavailable,
    /// <summary>A write may or may not have taken effect, and the follow-up read could not confirm it — 503.</summary>
    OutcomeUnknown,
}

/// <summary>
/// The one exception type the billing service throws. Its <see cref="Exception.Message"/> is always caller-safe:
/// it never carries an SDK type name, a URL, a credential or a request body.
/// </summary>
public class BillingException : Exception
{
    public BillingException(BillingFailure failure, string message, HttpStatusCode? providerStatus = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
        ProviderStatus = providerStatus;
    }

    public BillingFailure Failure { get; }

    /// <summary>The HTTP status Maxio answered with, when it answered at all.</summary>
    public HttpStatusCode? ProviderStatus { get; }

    /// <summary>The status PublicApi answers with.</summary>
    public HttpStatusCode HttpStatus => Failure switch
    {
        BillingFailure.InvalidRequest => HttpStatusCode.BadRequest,
        BillingFailure.NotFound => HttpStatusCode.NotFound,
        BillingFailure.Rejected => HttpStatusCode.UnprocessableEntity,
        BillingFailure.OutcomeUnknown => HttpStatusCode.ServiceUnavailable,
        // Our credentials/quota or Maxio's outage: never the caller's fault.
        _ => ProviderStatus == HttpStatusCode.TooManyRequests ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.BadGateway,
    };
}
