using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class BillingNotConfiguredException : Exception
{
    public BillingNotConfiguredException(string message) : base(message)
    {
    }
}
