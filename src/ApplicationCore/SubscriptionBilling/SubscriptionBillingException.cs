using System;

namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

public enum SubscriptionBillingErrorKind
{
    Configuration,
    Validation,
    NotFound,
    Conflict,
    Unprocessable,
    Upstream
}

public class SubscriptionBillingException : Exception
{
    public SubscriptionBillingException(
        SubscriptionBillingErrorKind kind,
        string message,
        int? upstreamStatusCode = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        UpstreamStatusCode = upstreamStatusCode;
    }

    public SubscriptionBillingErrorKind Kind { get; }

    public int? UpstreamStatusCode { get; }
}
