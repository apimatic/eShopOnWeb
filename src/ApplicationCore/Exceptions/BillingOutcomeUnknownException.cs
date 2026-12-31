using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// A write was sent to the billing provider but it is not known whether it took effect. The caller must look
/// the write up by its reference; it must neither report a failure nor send the write again.
/// </summary>
public class BillingOutcomeUnknownException : Exception
{
    public BillingOutcomeUnknownException(string operation, Exception? innerException = null)
        : base($"The outcome of '{operation}' at the billing provider is unknown.", innerException)
    {
    }
}
