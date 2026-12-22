using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// A Maxio Advanced Billing failure translated at the integration boundary, carrying only a
/// caller-safe message and — when the provider answered — the provider's HTTP status code.
/// A null <see cref="ProviderStatusCode"/> means no usable response was received (transport failure,
/// timeout, or a local credential problem); the exception-mapping boundary turns these into 5xx.
/// </summary>
public class MaxioProviderException : Exception
{
    public int? ProviderStatusCode { get; }

    public MaxioProviderException(string message, int? providerStatusCode, Exception? innerException = null)
        : base(message, innerException)
    {
        ProviderStatusCode = providerStatusCode;
    }
}