using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system could not complete an operation. The message is diagnostic: log it, don't show it to users.
/// </summary>
public class BillingProviderException : Exception
{
    public BillingProviderException(string message, bool isTransient, Exception? innerException = null)
        : base(message, innerException)
    {
        IsTransient = isTransient;
    }

    /// <summary>
    /// True when the same request may succeed if repeated later.
    /// </summary>
    public bool IsTransient { get; }
}
