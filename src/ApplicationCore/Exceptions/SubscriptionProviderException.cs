using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public sealed class SubscriptionProviderException : Exception
{
    public int StatusCode { get; }
    public bool OutcomeUnknown { get; }

    public SubscriptionProviderException(int statusCode, string message, bool outcomeUnknown = false, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
    }
}
