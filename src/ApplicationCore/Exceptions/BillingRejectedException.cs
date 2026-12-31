using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system understood the request and refused it. The message is suitable for showing to the caller.
/// </summary>
public class BillingRejectedException : Exception
{
    public BillingRejectedException(string message) : base(message)
    {
    }
}
