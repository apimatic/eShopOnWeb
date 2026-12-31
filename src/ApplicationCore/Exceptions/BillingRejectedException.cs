using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing request was understood but cannot be fulfilled as asked; retrying it unchanged will not help.
/// </summary>
public class BillingRejectedException : Exception
{
    public BillingRejectedException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}
