using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Base class for failures talking to the billing system of record.
/// </summary>
public abstract class BillingException : Exception
{
    protected BillingException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}
