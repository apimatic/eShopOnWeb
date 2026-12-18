using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class BillingRequestException : Exception
{
    public BillingRequestException(string message) : base(message)
    {
    }
}
