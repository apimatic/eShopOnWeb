using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>Maxio could not satisfy a billing request.</summary>
public class BillingServiceException : Exception
{
    public BillingServiceException(string message, Exception? innerException = null) : base(message, innerException)
    {
    }
}
