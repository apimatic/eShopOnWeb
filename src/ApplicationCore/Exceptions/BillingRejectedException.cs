using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing request was understood but refused, so repeating it unchanged will not help.
/// </summary>
public class BillingRejectedException : Exception
{
    public BillingRejectedException(string message) : base(message)
    {
    }
}
