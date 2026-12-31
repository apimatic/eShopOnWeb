using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing provider understood the request and refused it. Retrying unchanged will not help.
/// The message is safe to show to shoppers.
/// </summary>
public class BillingRejectedException : Exception
{
    public BillingRejectedException(string message) : base(message)
    {
    }
}
