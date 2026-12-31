using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system could not be reached or did not give a usable answer. The message is for logs, not callers.
/// </summary>
public class BillingUnavailableException : Exception
{
    public BillingUnavailableException(string message, bool isTransient, Exception? innerException = null)
        : base(message, innerException)
    {
        IsTransient = isTransient;
    }

    /// <summary>
    /// True for timeouts, throttling and outages, where a write may nevertheless have been applied; false for
    /// problems an operator has to fix, such as bad credentials.
    /// </summary>
    public bool IsTransient { get; }
}
