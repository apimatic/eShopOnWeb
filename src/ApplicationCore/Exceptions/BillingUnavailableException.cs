using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system could not be reached, is misconfigured or failed. The message is shown to
/// API callers, so it must not carry configuration or upstream details; log those instead.
/// </summary>
public class BillingUnavailableException : Exception
{
    public BillingUnavailableException(Exception? innerException = null)
        : this("Subscription billing is temporarily unavailable. Please try again later.", innerException)
    {
    }

    public BillingUnavailableException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}
