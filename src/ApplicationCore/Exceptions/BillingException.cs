using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Base type for billing failures. Messages are safe to show to API callers.
/// </summary>
public class BillingException : Exception
{
    public BillingException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}
