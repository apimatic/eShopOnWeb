using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class PaymentOperationException : Exception
{
    public PaymentOperationException(
        int statusCode,
        string message,
        Exception? innerException = null,
        bool outcomeUnknown = false,
        bool staleAuthorization = false)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        OutcomeUnknown = outcomeUnknown;
        StaleAuthorization = staleAuthorization;
    }

    public int StatusCode { get; }
    public bool OutcomeUnknown { get; }
    public bool StaleAuthorization { get; }
}
