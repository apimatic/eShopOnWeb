using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system could not be reached, is misconfigured or misbehaved. After a write, the outcome is unknown.
/// The message carries diagnostics and is not meant for the caller.
/// </summary>
public class BillingUnavailableException : Exception
{
    public BillingUnavailableException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}
