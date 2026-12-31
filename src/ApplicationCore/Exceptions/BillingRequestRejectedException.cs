using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The request was understood but cannot be fulfilled as it stands. The message is suitable for the caller.
/// </summary>
public class BillingRequestRejectedException : Exception
{
    public BillingRequestRejectedException(string message) : base(message)
    {
    }
}
