using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system understood the request and refused it. Retrying unchanged will not help.
/// The message is safe to show to the caller.
/// </summary>
public class BillingRejectedException : Exception
{
    public BillingRejectedException(string message) : base(message)
    {
    }
}
