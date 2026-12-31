using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system could not be used: unreachable, failing, or not configured correctly. When thrown by
/// a create operation the outcome is unknown, i.e. the record may exist.
/// The message is shown to callers, so diagnostic detail belongs in the log or the inner exception.
/// </summary>
public class BillingUnavailableException : Exception
{
    public const string DefaultMessage = "Subscription billing is temporarily unavailable. Please try again later.";

    public BillingUnavailableException(string message = DefaultMessage, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
