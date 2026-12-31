using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system could not be used: not configured, unreachable, or answering unexpectedly.
/// <see cref="Exception.Message"/> is diagnostic and must not be shown to the caller.
/// </summary>
public class BillingUnavailableException : Exception
{
    public BillingUnavailableException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}
