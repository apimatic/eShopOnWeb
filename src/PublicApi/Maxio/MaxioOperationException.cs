using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioOperationException : Exception
{
    public MaxioOperationException(int statusCode, string message, Exception? innerException = null, bool outcomeUnknown = false)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
    }

    public int StatusCode { get; }
    public bool OutcomeUnknown { get; }
}
