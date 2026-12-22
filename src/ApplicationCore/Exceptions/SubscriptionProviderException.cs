using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// A subscription-billing failure at the billing provider (Maxio Advanced Billing) — the provider
/// answered with an error status, was unreachable, or returned something unusable. The message is
/// caller-safe; it never carries SDK or framework internals.
/// </summary>
public class SubscriptionProviderException : Exception
{
    public SubscriptionProviderException(string message, int? providerStatusCode = null, Exception? innerException = null)
        : base(message, innerException)
    {
        ProviderStatusCode = providerStatusCode;
    }

    /// <summary>
    /// The provider's HTTP status when it answered; null for transport failures, missing
    /// credentials, or unreadable outcomes.
    /// </summary>
    public int? ProviderStatusCode { get; }
}