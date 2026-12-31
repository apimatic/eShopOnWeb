using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// A billing write may or may not have happened.
/// </summary>
public class BillingOutcomeUnknownException : Exception
{
    public BillingOutcomeUnknownException(Exception? innerException = null)
        : base("The billing provider has not confirmed the request yet. It may still complete: " +
               "check your subscriptions before trying again.", innerException)
    {
    }
}
