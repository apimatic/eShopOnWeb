using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

public class MaxioBillingException : Exception
{
    public MaxioBillingException(
        string message,
        int? providerStatusCode = null,
        IReadOnlyList<string>? errors = null,
        bool isTransportFailure = false,
        Exception? innerException = null)
        : base(message, innerException)
    {
        ProviderStatusCode = providerStatusCode;
        Errors = errors ?? [];
        IsTransportFailure = isTransportFailure;
    }

    public int? ProviderStatusCode { get; }

    public IReadOnlyList<string> Errors { get; }

    public bool IsTransportFailure { get; }
}
