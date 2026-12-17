using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class BillingProviderException : Exception
{
    public BillingProviderException(
        string message,
        int? providerStatusCode = null,
        bool isCallerFault = false,
        bool isOutcomeUnknown = false,
        Exception? innerException = null)
        : base(message, innerException)
    {
        ProviderStatusCode = providerStatusCode;
        IsCallerFault = isCallerFault;
        IsOutcomeUnknown = isOutcomeUnknown;
    }

    public int? ProviderStatusCode { get; }
    public bool IsCallerFault { get; }
    public bool IsOutcomeUnknown { get; }
}

