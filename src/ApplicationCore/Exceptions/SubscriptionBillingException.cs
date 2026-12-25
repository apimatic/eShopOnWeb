using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public sealed class SubscriptionBillingException : Exception
{
    public SubscriptionBillingException(int statusCode, string code, string message, bool outcomeUnknown = false, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        Code = code;
        OutcomeUnknown = outcomeUnknown;
    }

    public int StatusCode { get; }

    public string Code { get; }

    public bool OutcomeUnknown { get; }
}
