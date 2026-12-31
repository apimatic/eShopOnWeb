using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system understood the request and refused it. Retrying unchanged will not help.
/// </summary>
public class BillingRejectedException : Exception
{
    public BillingRejectedException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}
