using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system could not be reached or did not give a usable answer. Trying again later may succeed.
/// </summary>
public class BillingUnavailableException : Exception
{
    public BillingUnavailableException(string message, bool outcomeUnknown, Exception? innerException = null)
        : base(message, innerException)
    {
        OutcomeUnknown = outcomeUnknown;
    }

    /// <summary>
    /// True when the request may have taken effect even though it appeared to fail.
    /// </summary>
    public bool OutcomeUnknown { get; }
}
