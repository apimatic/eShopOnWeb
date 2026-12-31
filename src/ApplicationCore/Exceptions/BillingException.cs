using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system could not complete a request.
/// </summary>
public class BillingException : Exception
{
    public BillingException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}
