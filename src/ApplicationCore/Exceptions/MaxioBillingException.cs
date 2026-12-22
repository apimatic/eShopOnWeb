using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Raised by the Maxio subscription integration when the Maxio Advanced Billing provider
/// cannot complete an operation, or is unreachable. The message is always caller-safe
/// (never an SDK type name, URL or raw response body); <see cref="ProviderStatusCode"/>
/// carries the provider's HTTP status when it answered, or the app's mapped transport
/// outcome (502 unreachable, 504 timeout) when it did not.
/// </summary>
public class MaxioBillingException : Exception
{
    public int? ProviderStatusCode { get; }

    public MaxioBillingException(string message) : base(message)
    {
    }

    public MaxioBillingException(string message, int? providerStatusCode) : base(message)
    {
        ProviderStatusCode = providerStatusCode;
    }

    public MaxioBillingException(string message, int? providerStatusCode, Exception innerException)
        : base(message, innerException)
    {
        ProviderStatusCode = providerStatusCode;
    }
}