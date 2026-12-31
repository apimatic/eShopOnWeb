using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system could not be used: it is misconfigured, unreachable, throttling or failing.
/// When thrown by a write, the outcome of that write is unknown.
/// The message is meant for operators and must not be shown to shoppers.
/// </summary>
public class BillingUnavailableException : BillingException
{
    public BillingUnavailableException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}
