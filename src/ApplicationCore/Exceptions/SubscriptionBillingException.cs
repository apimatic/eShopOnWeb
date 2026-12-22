using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The subscription billing integration could not complete a call.
/// <see cref="ProviderStatusCode"/> is the Maxio Advanced Billing HTTP status when the provider
/// answered (4xx = the caller can act on it; everything else maps to a 5xx at the edge).
/// </summary>
public class SubscriptionBillingException : Exception
{
    public int? ProviderStatusCode { get; }

    public SubscriptionBillingException(string message, int? providerStatusCode = null, Exception? innerException = null)
        : base(message, innerException)
    {
        ProviderStatusCode = providerStatusCode;
    }
}