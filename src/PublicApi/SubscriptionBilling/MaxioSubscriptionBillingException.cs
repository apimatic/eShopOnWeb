using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

public sealed class MaxioSubscriptionBillingException : Exception
{
    public MaxioSubscriptionBillingException(int statusCode, string errorCode, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
    }

    public int StatusCode { get; }
    public string ErrorCode { get; }
}
