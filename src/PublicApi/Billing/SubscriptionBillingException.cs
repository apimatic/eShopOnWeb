using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// The single failure type the billing layer exposes. <see cref="StatusCode"/> is the HTTP status the caller gets and
/// <see cref="Message"/> is caller-safe (it never carries SDK type names, URLs or credentials).
/// <see cref="ExceptionMiddleware"/> turns it into the response.
/// </summary>
public sealed class SubscriptionBillingException : Exception
{
    public SubscriptionBillingException(int statusCode, string errorCode, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
    }

    public int StatusCode { get; }

    /// <summary>Stable machine-readable code, e.g. <c>plan_not_offered</c> or <c>outcome_unknown</c>.</summary>
    public string ErrorCode { get; }
}
