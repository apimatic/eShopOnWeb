using System;
namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class MaxioBillingException : Exception
{
    public int StatusCode { get; }
    public int? ProviderStatusCode { get; }
    public bool IsUnknownOutcome { get; }

    public MaxioBillingException(
        string message,
        int statusCode,
        int? providerStatusCode = null,
        bool isUnknownOutcome = false,
        Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        ProviderStatusCode = providerStatusCode;
        IsUnknownOutcome = isUnknownOutcome;
    }
}
