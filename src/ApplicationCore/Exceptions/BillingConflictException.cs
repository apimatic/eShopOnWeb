using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class BillingConflictException : Exception
{
    public BillingConflictException(string message) : base(message)
    {
    }
}

