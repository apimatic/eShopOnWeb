using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing provider could not be reached, or did not behave as expected. The message is safe to show to
/// callers; diagnostic detail belongs in the logs.
/// </summary>
public class BillingProviderException : Exception
{
    public BillingProviderException(string message, bool isTransient, Exception? innerException = null)
        : base(message, innerException)
    {
        IsTransient = isTransient;
    }

    /// <summary>True when the same request may succeed if it is retried later.</summary>
    public bool IsTransient { get; }
}
