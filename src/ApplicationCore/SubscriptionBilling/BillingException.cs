using System;

namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

public enum BillingErrorType
{
    Configuration,
    InvalidRequest,
    NotFound,
    Unprocessable,
    Upstream
}

public class BillingException : Exception
{
    public BillingException(BillingErrorType errorType, string message, int? upstreamStatusCode = null)
        : base(message)
    {
        ErrorType = errorType;
        UpstreamStatusCode = upstreamStatusCode;
    }

    public BillingException(BillingErrorType errorType, string message, Exception innerException)
        : base(message, innerException)
    {
        ErrorType = errorType;
    }

    public BillingErrorType ErrorType { get; }
    public int? UpstreamStatusCode { get; }
}
