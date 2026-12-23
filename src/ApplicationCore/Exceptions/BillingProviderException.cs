using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system failed, refused our credentials, or could not be reached.
/// </summary>
public class BillingProviderException : Exception
{
    public BillingProviderException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }

    /// <summary>The same request may succeed later.</summary>
    public bool IsTransient { get; init; }

    /// <summary>The request may have been carried out even though no usable response was received.</summary>
    public bool IsOutcomeUnknown { get; init; }
}
